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

namespace itexam_v2
{
    public class MvcApplication : System.Web.HttpApplication
    {
        protected void Application_Start()
        {
            AreaRegistration.RegisterAllAreas();
            GlobalConfiguration.Configure(WebApiConfig.Register);
            FilterConfig.RegisterGlobalFilters(GlobalFilters.Filters);
            if (LoadMetrics.Enabled)
            {
                GlobalFilters.Filters.Add(new LoadMetrics.RouteFilter(), int.MinValue);
                DbInterception.Add(new LoadMetricsCommands());
            }
            RouteConfig.RegisterRoutes(RouteTable.Routes);
            BundleConfig.RegisterBundles(BundleTable.Bundles);
        }

        protected void Application_BeginRequest()
        {
            if (LoadMetrics.Enabled) LoadMetrics.Begin(Context);
        }

        protected void Application_EndRequest()
        {
            if (LoadMetrics.Enabled) LoadMetrics.End(Context);
        }
    }
}
