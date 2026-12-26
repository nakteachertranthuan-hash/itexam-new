using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Http;

namespace itexam_v2
{
    public static class WebApiConfig
    {
        public static void Register(HttpConfiguration config)
        {
            // Never expose provider or framework exception detail to API clients.
            config.IncludeErrorDetailPolicy = IncludeErrorDetailPolicy.Never;

            // Web API routes
            config.MapHttpAttributeRoutes();

            config.Routes.MapHttpRoute(
                name: "DefaultApi",
                routeTemplate: "api/{controller}/{id}",
                defaults: new { id = RouteParameter.Optional }
            );
        }
    }
}
