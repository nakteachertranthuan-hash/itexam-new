// Disposable CI diagnostic assembly, never part of production app or artifact.
using System;
using System.Configuration;
using System.Data.Common;
using System.Data.Entity.Infrastructure.Interception;
using System.Data.SqlClient;
using System.IO;
using System.Web;
using System.Web.Hosting;
using System.Web.Mvc;
[assembly: PreApplicationStartMethod(typeof(ITExamCiLoginDiagnostic.Bootstrap), "Start")]
namespace ITExamCiLoginDiagnostic {
    public static class Bootstrap {
        private static bool started;
        public static void Start() {
            if (started) return;
            var setting=ConfigurationManager.ConnectionStrings["ItExamDbConnection"];
            if (ConfigurationManager.AppSettings["ITExam:CiLoginDiagnostic"]!="true" || setting==null)
                throw new InvalidOperationException("CI diagnostic only.");
            var b=new SqlConnectionStringBuilder(setting.ConnectionString);
            if (b.DataSource!="tcp:127.0.0.1,15433" || b.InitialCatalog!="ITExam_LoadTest_CI" ||
                b.IntegratedSecurity || b.UserID!="ITExamLabWeb" || !b.Encrypt || !b.TrustServerCertificate ||
                b.AttachDBFilename.Length!=0 || b.FailoverPartner.Length!=0)
                throw new InvalidOperationException("CI diagnostic SQL scope rejected.");
            b.Password="";
            DbInterception.Add(new SafeInterceptor());
            GlobalFilters.Filters.Add(new SafeExceptionFilter(),int.MaxValue);
            started=true;
        }
    }
    internal static class SafeEvidence {
        private static readonly object Gate=new object();
        internal static bool IsLogin(HttpContext c) {
            try {
            if (c==null) return false;
            return c.Request.HttpMethod=="POST" && c.Request.IsSecureConnection &&
                   c.Request.Url!=null && c.Request.Url.Host=="itexam-load.staging.example" &&
                   c.Request.Url.Port==18443 && c.Request.Path=="/Account/Login" &&
                   (c.Request.UserHostAddress=="127.0.0.1" || c.Request.UserHostAddress=="::1" || c.Request.UserHostAddress=="::ffff:127.0.0.1");
            }catch{return false;}
        }
        internal static string Error(Exception e) {
            if(e==null) return "none";
            var text="";
            for(int i=0;e!=null && i<6;i++,e=e.InnerException) {
                if(text.Length>0)text+="/";
                text+=e.GetType().Name;
                var sql=e as SqlException;
                if(sql!=null)text+=":SqlNumber="+sql.Number;
            }
            return text;
        }
        internal static void Write(string safe) {
            try {
                var path=HostingEnvironment.MapPath("~/App_Data/itexam-ci-login-diagnostic.log");
                if(string.IsNullOrEmpty(path))return;
                lock(Gate)File.AppendAllText(path,safe+Environment.NewLine);
            }catch { /* Never change application behavior on diagnostics IO. */ }
        }
        internal static string Phase(DbCommand c) {
            var t=c.CommandText??"";
            if(t.IndexOf("CREATE DATABASE",StringComparison.OrdinalIgnoreCase)>=0)return "create-database";
            if(t.IndexOf("db_id(",StringComparison.OrdinalIgnoreCase)>=0 &&
                t.IndexOf("sys.databases",StringComparison.OrdinalIgnoreCase)>=0)return "database-exists";
            if(t.IndexOf("__MigrationHistory",StringComparison.OrdinalIgnoreCase)>=0)return "migration-history";
            if(t.IndexOf("UPDLOCK",StringComparison.OrdinalIgnoreCase)>=0 &&
               t.IndexOf("Users",StringComparison.OrdinalIgnoreCase)>=0)return "lock-user";
            if(t.IndexOf("Users",StringComparison.OrdinalIgnoreCase)>=0 &&
               t.IndexOf("UPDATE",StringComparison.OrdinalIgnoreCase)>=0)return "user-update";
            if(t.IndexOf("Users",StringComparison.OrdinalIgnoreCase)>=0)return "user-query";
            return "other";
        }
    }
    internal sealed class SafeInterceptor : DbCommandInterceptor {
        private const string Key="ITExam.CiLoginDiag.Phase";
        private static void Begin<T>(DbCommand c,DbCommandInterceptionContext<T> ctx) {
            if(!SafeEvidence.IsLogin(HttpContext.Current))return;
            var phase=SafeEvidence.Phase(c);
            ctx.SetUserState(Key,phase);
            SafeEvidence.Write("db begin phase="+phase);
        }
        private static void End<T>(DbCommandInterceptionContext<T> ctx) {
            var phase=ctx.FindUserState(Key) as string;
            if(phase==null)return;
            string zero="unknown";
            if(phase=="database-exists" && ctx.Exception==null) {
                object value=ctx.Result;
                if(value is int)zero=((int)value==0)?"true":"false";
            }
            SafeEvidence.Write("db end phase="+phase+" zero="+zero+" error="+SafeEvidence.Error(ctx.Exception));
        }
        public override void ScalarExecuting(DbCommand c,DbCommandInterceptionContext<object> ctx){Begin(c,ctx);}
        public override void ScalarExecuted(DbCommand c,DbCommandInterceptionContext<object> ctx){End(ctx);}
        public override void NonQueryExecuting(DbCommand c,DbCommandInterceptionContext<int> ctx){Begin(c,ctx);}
        public override void NonQueryExecuted(DbCommand c,DbCommandInterceptionContext<int> ctx){End(ctx);}
        public override void ReaderExecuting(DbCommand c,DbCommandInterceptionContext<DbDataReader> ctx){Begin(c,ctx);}
        public override void ReaderExecuted(DbCommand c,DbCommandInterceptionContext<DbDataReader> ctx){End(ctx);}
    }
    internal sealed class SafeExceptionFilter : IExceptionFilter {
        public void OnException(ExceptionContext c){
            if(SafeEvidence.IsLogin(HttpContext.Current))
                SafeEvidence.Write("mvc error="+SafeEvidence.Error(c.Exception));
        }
    }
    public sealed class ErrorModule : IHttpModule {
        public void Init(HttpApplication app){app.Error+=OnError;}
        private static void OnError(object sender,EventArgs args){
            var app=(HttpApplication)sender;
            if(SafeEvidence.IsLogin(app.Context))
                SafeEvidence.Write("aspnet error="+SafeEvidence.Error(app.Server.GetLastError()));
        }
        public void Dispose(){}
    }
}
