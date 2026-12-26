using System;
using System.Collections.Generic;
using System.Data.Entity.Infrastructure.Interception;
using System.Linq;
using System.Web;
using System.Web.Http;
using System.Web.Helpers;
using System.Web.Security;
using System.Web.Mvc;
using System.Web.Optimization;
using System.Web.Routing;
using itexam_v2.Services;
using itexam_v2.Services.Auth;
using itexam_v2.Common.Enums;
using itexam_v2.Helpers.Session;

namespace itexam_v2
{
    public class MvcApplication : System.Web.HttpApplication
    {
        protected void Application_Start()
        {
            if (QaIsolation.FunctionalRequested)
            {
                AntiForgeryConfig.RequireSsl = true;
                AntiForgeryConfig.CookieName = "__RequestVerificationToken_ITEXAM_QA";
            }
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
        }

        protected void Application_BeginRequest()
        {
            if (QaIsolation.Enabled)
            {
                var request = Request;
                bool functional = QaIsolation.FunctionalRequested;
                bool allowed;
                if (functional)
                {
                    // Do not trust proxy scheme or override headers. IIS must report HTTPS directly.
                    bool overrideOrEncodedBody = request.Headers.GetValues("X-HTTP-Method-Override") != null ||
                        request.Headers.GetValues("X-HTTP-Method") != null ||
                        request.Headers.GetValues("X-Method-Override") != null ||
                        request.Headers.GetValues("Transfer-Encoding") != null ||
                        request.Headers.GetValues("Content-Encoding") != null ||
                        request.Headers.GetValues("Authorization") != null ||
                        request.Headers.GetValues("Proxy-Authorization") != null ||
                        (request.Headers.GetValues("Content-Type")?.Length ?? 0) > 1;
                    var iisOriginalTarget = QaIsolation.ReadIisOriginalTarget(() => request.ServerVariables["UNENCODED_URL"]);
                    allowed = QaIsolation.AllowsFunctionalRequest(request.HttpMethod, request.Url?.Host,
                        request.Headers["Host"], request.RawUrl, request.Path, iisOriginalTarget, request.ApplicationPath,
                        request.IsSecureConnection && request.Url?.Scheme == Uri.UriSchemeHttps, request.Url?.Port ?? -1, overrideOrEncodedBody,
                        request.Headers.GetValues(QaIsolation.FunctionalHeader));
                    if (allowed)
                    {
                        // Reject MVC's method-override form key and every other unexpected/duplicate key
                        // before AcquireRequestState, model binding or action execution. Never log field values.
                        try
                        {
                            if (request.HttpMethod == "POST")
                            {
                                if (request.ContentLength <= 0 || request.ContentLength > 8192)
                                    allowed = false;
                                else
                                {
                                    var form = request.Unvalidated.Form;
                                    allowed = QaIsolation.AllowsFunctionalPostForm(request.Path, request.ContentType,
                                        request.ContentLength, form.AllKeys,
                                        key => form.GetValues(key)?.Length ?? 0);
                                }
                            }
                            else if (request.ContentLength != 0)
                                allowed = false;
                        }
                        catch (HttpException) { allowed = false; }
                        if (allowed) allowed = QaIsolation.VerifyConfiguredDatabaseMarker();
                    }
                }
                else
                {
                    allowed = QaIsolation.AllowsSmokeGet(request.HttpMethod, request.Url?.Host, request.RawUrl,
                        request.Path, request.ApplicationPath, request.IsSecureConnection,
                        request.Headers["Cookie"] != null || request.Headers["Authorization"] != null);
                }

                ApplyQaResponseHeaders(functional && allowed);
                if (functional && allowed)
                {
                    Context.Items[QaIsolation.FunctionalRequestKey] = true;
                    return;
                }
                if (!functional && allowed && request.RawUrl != "/qa-smoke")
                    return; // original non-interactive smoke GETs, no session in smoke Web.config
                FinishQaRequest(!functional && allowed);
                return;
            }
            if (LoadMetrics.Enabled) LoadMetrics.Begin(Context);
        }

        protected void Application_PostAuthenticateRequest()
        {
            if (!QaIsolation.FunctionalRequested || !(Context.Items[QaIsolation.FunctionalRequestKey] is bool admitted) || !admitted)
                return;
            bool protectedRoute = Request.RawUrl == QaIsolation.FunctionalProofPath || Request.RawUrl == QaIsolation.FunctionalLogoutPath;
            var identity = Context.User?.Identity;
            bool exactTicket = protectedRoute && QaIsolation.HasExactFunctionalTicket(identity as FormsIdentity, identity?.Name);
            if (protectedRoute && !exactTicket)
            {
                Context.Items.Remove(QaIsolation.FunctionalRequestKey);
                ApplyQaResponseHeaders(false);
                FinishQaRequest(false, 401);
                return;
            }

            // Validate functional POST tokens before AcquireRequestState, MVC authorization
            // filters (including CustomAuth/Touch), or TempData can mutate any SQL state.
            // Anonymous Login and exact synthetic Logout are the only admitted POST identities.
            // MVC's ValidateAntiForgeryToken remains in place as defense in depth.
            if (Request.HttpMethod == "POST")
            {
                if (!FunctionalQaPostGate.AllowsIdentity(Request.RawUrl == QaIsolation.FunctionalLoginPath,
                    Request.RawUrl == QaIsolation.FunctionalLogoutPath, identity?.IsAuthenticated == true, exactTicket))
                {
                    Context.Items.Remove(QaIsolation.FunctionalRequestKey);
                    ApplyQaResponseHeaders(false);
                    FinishQaRequest(false, 401);
                    return;
                }
                int status = FunctionalQaPostGate.ValidationStatus(AntiForgery.Validate);
                if (status != 0)
                {
                    Context.Items.Remove(QaIsolation.FunctionalRequestKey);
                    ApplyQaResponseHeaders(false);
                    FinishQaRequest(false, status);
                    return;
                }
            }
        }

        // The header is checked before AcquireRequestState. This second guard prevents
        // MVC filters/actions from touching any pre-existing non-fixture session.
        protected void Application_PostAcquireRequestState()
        {
            if (!QaIsolation.FunctionalRequested || !(Context.Items[QaIsolation.FunctionalRequestKey] is bool admitted) || !admitted)
                return;
            var session = new SessionHelper().GetCurrentSession();
            bool protectedRoute = Request.RawUrl == QaIsolation.FunctionalProofPath || Request.RawUrl == QaIsolation.FunctionalLogoutPath;
            var identity = Context.User?.Identity as FormsIdentity;
            bool validSession = session != null && QaIsolation.IsConfiguredSyntheticStudent(session.UserId, session.Username, session.Email, session.Role) &&
                session.AuthProvider == AuthProviderType.Local && QaIsolation.HasExactFunctionalTicket(identity, session.Username);
            if (!QaIsolation.FunctionalEnabled || ((protectedRoute || session != null) && !validSession))
            {
                Context.Items.Remove(QaIsolation.FunctionalRequestKey);
                ApplyQaResponseHeaders(false);
                FinishQaRequest(false, 401);
            }
        }

        private void ApplyQaResponseHeaders(bool allowSelfForm)
        {
            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            Response.Headers["Referrer-Policy"] = "no-referrer";
            Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action " +
                (allowSelfForm ? "'self'" : "'none'");
            Response.TrySkipIisCustomErrors = true;
            Response.SuppressFormsAuthenticationRedirect = true;
        }

        private void FinishQaRequest(bool smokeReady, int deniedStatus = 503)
        {
            Response.Clear();
            Response.StatusCode = smokeReady ? 200 : deniedStatus;
            Response.ContentType = "text/plain; charset=utf-8";
            Response.Write(smokeReady ? "ITExam QA isolation mode active." : "QA unavailable.");
            CompleteRequest();
        }

        protected void Application_EndRequest()
        {
            if (!QaIsolation.Enabled && LoadMetrics.Enabled) LoadMetrics.End(Context);
        }
    }
}
