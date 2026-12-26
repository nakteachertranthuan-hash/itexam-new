// Disposable read-only EF existence check; exact scoped web SQL login, no DDL/Update/Seed.
using System;
using System.Data.Entity;
using System.Data.SqlClient;
using System.IO;
using System.Xml;
internal static class ProbeCiEfExists {
    static string Error(Exception e) {
        var text="";
        for(int i=0;e!=null && i<6;i++,e=e.InnerException){
            if(text.Length>0)text+="/";
            text+=e.GetType().Name;
            var sql=e as SqlException;
            if(sql!=null)text+=":SqlNumber="+sql.Number;
        }
        return text;
    }
    static int Main(string[] args) {
        try {
            if(args.Length!=1 || Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true" ||
               Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted" ||
               Environment.GetEnvironmentVariable("GITHUB_REPOSITORY")!="nakteachertranthuan-hash/itexam-new" ||
               Environment.GetEnvironmentVariable("GITHUB_REF")!="refs/heads/lab/itexam-ci-login-pinned-schema")throw new InvalidOperationException("CI scope.");
            string path=Path.GetFullPath(args[0]);
            string exact=Path.Combine(Path.GetFullPath(Environment.GetEnvironmentVariable("RUNNER_TEMP")),
                @"itexam-iis-load-lab\site\App_Data\ITExamConfig\connectionStrings.config");
            if(!string.Equals(path,exact,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Config scope.");
            var xml=new XmlDocument();xml.XmlResolver=null;xml.Load(path);
            var node=xml.SelectSingleNode("/connectionStrings/add[@name='ItExamDbConnection']");
            if(node==null)throw new InvalidOperationException("Missing connection.");
            var b=new SqlConnectionStringBuilder(node.Attributes["connectionString"].Value);
            if(b.DataSource!="tcp:127.0.0.1,15433" || b.InitialCatalog!="ITExam_LoadTest_CI" ||
               b.IntegratedSecurity || b.UserID!="ITExamLabWeb" || !b.Encrypt || !b.TrustServerCertificate ||
               b.AttachDBFilename.Length!=0 || b.FailoverPartner.Length!=0)
                throw new InvalidOperationException("Wrong SQL scope.");
            var cs=b.ConnectionString;b.Password="";
            using(var c=new SqlConnection(cs)){
                c.Open();
                using(var cmd=c.CreateCommand()){
                    cmd.CommandText=@"SELECT DB_NAME(),ORIGINAL_LOGIN(),CONVERT(varchar(48),CONNECTIONPROPERTY('local_net_address')),
                        CONVERT(varchar(20),CONNECTIONPROPERTY('auth_scheme')),
                        CONVERT(varchar(32),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.LoadTest')),
                        IS_SRVROLEMEMBER('sysadmin'),IS_MEMBER('db_owner'),IS_MEMBER('db_datareader'),IS_MEMBER('db_datawriter'),
                        (SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE ContextKey=N'itexam_v2.Migrations.Configuration')";
                    using(var r=cmd.ExecuteReader()){
                        if(!r.Read()||r.GetString(0)!="ITExam_LoadTest_CI"||r.GetString(1)!="ITExamLabWeb"||
                           r.GetString(2)!="127.0.0.1"||r.GetString(3)!="SQL"||r.GetString(4)!="isolated-staging"||
                           r.GetInt32(5)!=0||r.GetInt32(6)!=0||r.GetInt32(7)!=1||r.GetInt32(8)!=1||r.GetInt32(9)!=42)
                           throw new InvalidOperationException("Effective SQL scope mismatch.");
                    }
                }
            }
            // A separate CLOSED connection is required: the EF provider returns true immediately if already open.
            using(var ef=new DbContext(new SqlConnection(cs),true)) {
                bool exists=ef.Database.Exists();
                Console.WriteLine(exists?"EF_EXISTS_TRUE":"EF_EXISTS_FALSE");
            }
            return 0;
        }catch(Exception e){Console.WriteLine("EF_EXISTS_ERROR type="+Error(e));return 1;}
    }
}
