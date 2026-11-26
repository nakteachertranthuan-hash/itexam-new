using itexam_v2.Services.Auth;
using Microsoft.AspNet.SignalR;
using Microsoft.Owin;
using Owin;

[assembly: OwinStartup(typeof(itexam_v2.Startup))]

namespace itexam_v2
{
    public sealed class Startup
    {
        public void Configuration(IAppBuilder app)
        {
            GlobalHost.HubPipeline.AddModule(new RevalidateLoginAlertGroups());
            app.MapSignalR(new HubConfiguration { EnableJavaScriptProxies = false });
        }
    }
}
