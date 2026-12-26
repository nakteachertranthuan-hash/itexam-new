using System;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using itexam_v2.Data;

namespace itexam_v2.Services.Admin
{
    internal enum AdminImportMode { Blocked, Legacy, Enabled, Paused }
    internal sealed class AdminImportGateException : InvalidOperationException
    {
        internal AdminImportGateException():base("Import admission unavailable."){}
    }
    // The database-level latch survives a model/table rollback. No runtime
    // method creates/removes it. A separately reviewed operator transition
    // must use this exact exclusive app lock after draining all legacy nodes.
    internal static class AdminImportGate
    {
        internal const string Setting="AdminImport:DurableEnabled";
        internal const string Marker="ITExam.DurableStudentImport.v1";
        internal const string ActivationLock="ITExam.AdminStudentImport.Activation.v1";
        internal const string Protocol="durable-v1";
        internal static Func<string> ReadSetting=()=>ConfigurationManager.AppSettings[Setting];
        internal static bool Readable(AdminImportMode mode)=>mode==AdminImportMode.Enabled||mode==AdminImportMode.Paused;
        internal static AdminImportMode Resolve(bool permission,bool markerFound,bool markerValid,bool schema,bool enabled)
        {
            if(!permission)return AdminImportMode.Blocked;
            if(!markerFound)return enabled?AdminImportMode.Blocked:AdminImportMode.Legacy;
            if(!markerValid||!schema)return AdminImportMode.Blocked;
            return enabled?AdminImportMode.Enabled:AdminImportMode.Paused;
        }
        private static SqlCommand Cmd(SqlConnection c,SqlTransaction t,string sql)
        {var cmd=c.CreateCommand();cmd.Transaction=t;cmd.CommandTimeout=12;cmd.CommandText=sql;return cmd;}
        internal static AdminImportMode ReadMode(ItExamDbContext db)
        {
            var c=db?.Database.Connection as SqlConnection;
            if(c==null||c.State!=ConnectionState.Closed||db.Database.CurrentTransaction!=null||
                System.Transactions.Transaction.Current!=null)return AdminImportMode.Blocked;
            try
            {
                c.Open();using(var tx=c.BeginTransaction(IsolationLevel.ReadCommitted))
                {var mode=Inside(c,tx);tx.Commit();return mode;}
            }
            catch(Exception){return AdminImportMode.Blocked;}
            finally{try{if(c.State!=ConnectionState.Closed)c.Close();}catch(Exception){}}
        }
        // Must be invoked on the same transaction as legacy/durable admission
        // writes. Operator latch writes require an exclusive lock of this name.
        internal static AdminImportMode Inside(SqlConnection c,SqlTransaction t)
        {
            if(QaIsolation.Enabled||c==null||t==null||c.State!=ConnectionState.Open)return AdminImportMode.Blocked;
            try
            {
                string raw=ReadSetting();bool enabled=false;
                if(raw!=null&&!bool.TryParse(raw,out enabled))return AdminImportMode.Blocked;
                using(var cmd=Cmd(c,t,@"DECLARE @rc int; EXEC @rc=sys.sp_getapplock @Resource=@r,@LockMode='Shared',
@LockOwner='Transaction',@DbPrincipal='public',@LockTimeout=3000; SELECT @rc;"))
                {cmd.Parameters.AddWithValue("@r",ActivationLock);if((int)cmd.ExecuteScalar()<0)return AdminImportMode.Blocked;}
                // An empty metadata view is NOT proof of absence without
                // explicit database-wide metadata visibility. Never infer
                // legacy from an invisible latch.
                using(var cmd=Cmd(c,t,@"SELECT CASE WHEN HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','VIEW DEFINITION')=1
THEN 1 ELSE 0 END;"))
                    if((int)cmd.ExecuteScalar()!=1)return AdminImportMode.Blocked;
                bool found=false,valid=false;
                using(var cmd=Cmd(c,t,@"SELECT name,CONVERT(nvarchar(128),value)
FROM sys.extended_properties WHERE class=0 AND major_id=0 AND minor_id=0
AND name COLLATE Latin1_General_100_CI_AS=@marker;"))
                {
                    cmd.Parameters.AddWithValue("@marker",Marker);
                    using(var reader=cmd.ExecuteReader())
                    {
                        if(reader.Read())
                        {
                            found=true;valid=reader.GetString(0)==Marker&&!reader.IsDBNull(1)&&reader.GetString(1)=="1";
                            if(reader.Read())valid=false;
                        }
                    }
                }
                if(!found)
                {
                    // A missing latch is not a legacy license if any durable
                    // history is still retained; fail closed on accidental
                    // removal. No runtime path ever removes the latch.
                    using(var cmd=Cmd(c,t,"SELECT CASE WHEN OBJECT_ID(N'dbo.AdminStudentImportJobs',N'U') IS NULL THEN 0 ELSE 1 END;"))
                        if((int)cmd.ExecuteScalar()==1)
                            using(var rows=Cmd(c,t,"SELECT TOP(1) 1 FROM dbo.AdminStudentImportJobs;"))
                                if(rows.ExecuteScalar()!=null)return AdminImportMode.Blocked;
                    return Resolve(true,false,false,false,enabled);
                }
                if(!valid)return AdminImportMode.Blocked;
                // Exact EF history and critical schema shape required only
                // once the latch exists; schema49 is not required for known
                // preactivation legacy mode.
                using(var cmd=Cmd(c,t,@"SELECT CASE WHEN OBJECT_ID(N'dbo.AdminStudentImportJobs',N'U') IS NOT NULL
AND OBJECT_ID(N'dbo.AdminStudentImportRows',N'U') IS NOT NULL
AND COL_LENGTH(N'dbo.AdminStudentImportJobs',N'JobId')=16
AND COL_LENGTH(N'dbo.AdminStudentImportJobs',N'SessionSha256')=32
AND COL_LENGTH(N'dbo.AdminStudentImportJobs',N'StampSha256')=32
AND COL_LENGTH(N'dbo.AdminStudentImportJobs',N'LeaseUntilUtc')=8
AND COL_LENGTH(N'dbo.AdminStudentImportRows',N'InputCipher')=-1
AND COL_LENGTH(N'dbo.AdminStudentImportRows',N'ResultCipher')=-1
AND EXISTS(SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId=N'202612261605000_AddDurableStudentImportJobs'
AND ContextKey=N'itexam_v2.Migrations.Configuration')
AND EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.AdminStudentImportJobs') AND name=N'UX_AdminImport_Request' AND is_unique=1)
AND EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.AdminStudentImportJobs') AND name=N'UX_AdminImport_ActiveOwner' AND is_unique=1 AND has_filter=1)
THEN 1 ELSE 0 END;"))
                    return Resolve(true,true,true,(int)cmd.ExecuteScalar()==1,enabled);
            }
            catch(Exception){return AdminImportMode.Blocked;}
        }
        internal static void RequireLegacy(SqlConnection c,SqlTransaction t)
        {if(Inside(c,t)!=AdminImportMode.Legacy)throw new AdminImportGateException();}
    }
}
