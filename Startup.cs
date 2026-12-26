using System;
using System.Data.Entity;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Services;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Practices;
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
            if (QaIsolation.Enabled) return;
            GlobalHost.HubPipeline.AddModule(new RevalidateLoginAlertGroups());
            app.MapSignalR(new HubConfiguration { EnableJavaScriptProxies = false });
            ExamPracticeCaptureWorker.Start();
            PracticeDriveQueueWorker.Start();
            ExamExpiryBackgroundWorker.Start();
            PracticeDrawingUploadWorker.Start();
        }
    }
}
