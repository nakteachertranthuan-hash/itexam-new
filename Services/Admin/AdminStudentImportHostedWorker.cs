using System;
using System.Threading;
using System.Web.Hosting;
using itexam_v2.Data;

namespace itexam_v2.Services.Admin
{
    // Explicitly DB-latched feature only. No dependency on Drive, mail or other
    // external services. IIS may sleep/recycle; SQL leases preserve progress.
    internal sealed class AdminStudentImportHostedWorker : IRegisteredObject
    {
        private static readonly object Gate=new object();
        private static AdminStudentImportHostedWorker _instance;
        private static int _probing;
        private readonly Timer _timer;
        private readonly AdminStudentImportWake _wake=new AdminStudentImportWake(()=>new ItExamDbContext());
        private int _running,_stopped;
        private AdminStudentImportHostedWorker()
        {
            _timer=new Timer(_=>QueueWake(),null,Timeout.Infinite,Timeout.Infinite);
            try{HostingEnvironment.RegisterObject(this);_timer.Change(TimeSpan.Zero,TimeSpan.FromSeconds(5));}
            catch{_timer.Dispose();try{HostingEnvironment.UnregisterObject(this);}catch(Exception){}throw;}
        }
        // One asynchronous gate check at application startup (no SQL work in
        // Application_Start). Legacy-known-absent never registers a timer.
        // Durable requests can re-probe if startup occurred during SQL outage.
        internal static void ProbeOnStartupOrAdmission()
        {
            if(QaIsolation.Enabled||!HostingEnvironment.IsHosted)return;
            lock(Gate)
            {
                if(_instance!=null){_instance.QueueWake();return;}
                if(Interlocked.Exchange(ref _probing,1)!=0)return;
            }
            try
            {
                HostingEnvironment.QueueBackgroundWorkItem(stopping=>{
                    try
                    {
                        if(stopping.IsCancellationRequested||QaIsolation.Enabled)return;
                        AdminImportMode mode=AdminImportMode.Blocked;
                        for(int attempt=0;attempt<3&&!stopping.IsCancellationRequested;attempt++)
                        {
                            using(var db=new ItExamDbContext())mode=AdminImportGate.ReadMode(db);
                            if(mode!=AdminImportMode.Blocked)break;
                            if(attempt<2&&stopping.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)))return;
                        }
                        if(!AdminImportGate.Readable(mode))return;
                        lock(Gate)
                            if(!stopping.IsCancellationRequested&&!QaIsolation.Enabled&&_instance==null)
                                _instance=new AdminStudentImportHostedWorker();
                    }
                    catch(Exception){} // fixed no-log gate failure; no credentials or raw SQL
                    finally{Interlocked.Exchange(ref _probing,0);}
                });
            }
            catch(Exception){Interlocked.Exchange(ref _probing,0);}
        }
        private void QueueWake()
        {
            if(QaIsolation.Enabled||Volatile.Read(ref _stopped)!=0||Interlocked.Exchange(ref _running,1)!=0)return;
            try
            {
                HostingEnvironment.QueueBackgroundWorkItem(stopping=>{
                    try
                    {
                        if(stopping.IsCancellationRequested||Volatile.Read(ref _stopped)!=0||QaIsolation.Enabled)return;
                        using(var db=new ItExamDbContext())
                            if(!AdminImportGate.Readable(AdminImportGate.ReadMode(db)))return;
                        _wake.RunOnce(stopping); // bounded one wake, paused latch drains
                    }
                    catch(Exception){}
                    finally{Interlocked.Exchange(ref _running,0);}
                });
            }
            catch(Exception){Interlocked.Exchange(ref _running,0);}
        }
        public void Stop(bool immediate)
        {
            if(Interlocked.Exchange(ref _stopped,1)!=0)return;
            _timer.Dispose();
            lock(Gate){if(ReferenceEquals(_instance,this))_instance=null;}
            HostingEnvironment.UnregisterObject(this);
        }
    }
}
