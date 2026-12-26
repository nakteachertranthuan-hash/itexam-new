using System;
using System.Data;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Mvc;
using ClosedXML.Excel;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Filters;
using itexam_v2.Helpers.Security;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Admin;
using Newtonsoft.Json;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    public sealed partial class AdminStudentImportBatchLifecycleTests
    {
        private static string Stage2Fixture(string suffix)
        {
            if(suffix!="Gate"&&suffix!="Http")throw new InvalidOperationException();
            var sql=new SqlConnectionStringBuilder(HandoffSql());
            sql.InitialCatalog+="_Stage2"+suffix;
            new DbMigrator(new Configuration{TargetDatabase=new DbConnectionInfo(sql.ConnectionString,"System.Data.SqlClient")}).Update();
            return sql.ConnectionString;
        }
        private static void SyntheticMarker(string cs,bool add)
        {
            // Only this exact derived synthetic fixture can test a marker.
            var b=new SqlConnectionStringBuilder(cs);
            if(!b.InitialCatalog.EndsWith("_Stage2Gate",StringComparison.Ordinal)&&!b.InitialCatalog.EndsWith("_Stage2Http",StringComparison.Ordinal))
                throw new InvalidOperationException();
            using(var c=new SqlConnection(cs)){c.Open();using(var tx=c.BeginTransaction())using(var cmd=c.CreateCommand())
            {
                cmd.Transaction=tx;cmd.CommandText=@"DECLARE @rc int;EXEC @rc=sys.sp_getapplock @Resource=@r,@LockMode='Exclusive',
@LockOwner='Transaction',@DbPrincipal='public',@LockTimeout=3000;
IF @rc<0 THROW 51100,'Synthetic marker lock denied',1;";
                cmd.Parameters.AddWithValue("@r",AdminImportGate.ActivationLock);cmd.ExecuteNonQuery();
                cmd.CommandText=add?"EXEC sys.sp_addextendedproperty @name=@m,@value=N'1';":"EXEC sys.sp_dropextendedproperty @name=@m;";
                cmd.Parameters.Clear();cmd.Parameters.AddWithValue("@m",AdminImportGate.Marker);cmd.ExecuteNonQuery();tx.Commit();
            }}
        }
        private static AdminImportMode Mode(string cs){using(var db=Open(cs))return AdminImportGate.ReadMode(db);}
        private static AdminImportMode ImpersonatedMode(string cs)
        {
            using(var c=new SqlConnection(cs)){c.Open();using(var cmd=c.CreateCommand())
            {
                cmd.CommandText="EXECUTE AS USER='QA_ImportMarkerReader';";cmd.ExecuteNonQuery();
                try{using(var tx=c.BeginTransaction()){var mode=AdminImportGate.Inside(c,tx);tx.Commit();return mode;}}
                finally{cmd.CommandText="REVERT;";cmd.ExecuteNonQuery();}
            }}
        }
        private static UserSessionModel SessionOwner(string cs,ImportLedgerAuthority a)
        {
            using(var db=Open(cs)){var u=db.Users.Single(x=>x.Id==a.OwnerId);return new UserSessionModel{UserId=u.Id,Role=u.Role,SchoolId=u.SchoolId,SecurityStamp=u.SecurityStamp};}
        }
        [Test]
        public async Task DurableImportLatchRequiresMetadataAndBlocksLegacyWritesAtTransactionBoundary()
        {
            string cs=Stage2Fixture("Gate");var seed=new WakeSeed(cs);var read=AdminImportGate.ReadSetting;string flag=null;
            AdminImportGate.ReadSetting=()=>flag;
            bool marker=false;
            try
            {
                Assert.That(Mode(cs),Is.EqualTo(AdminImportMode.Legacy));
                flag="true";Assert.That(Mode(cs),Is.EqualTo(AdminImportMode.Blocked),"Flag alone cannot activate.");
                flag="invalid";Assert.That(Mode(cs),Is.EqualTo(AdminImportMode.Blocked));
                flag=null;
                Execute(cs,"CREATE USER [QA_ImportMarkerReader] WITHOUT LOGIN;");
                try
                {
                    Assert.That(ImpersonatedMode(cs),Is.EqualTo(AdminImportMode.Blocked),"Unknown visibility is not absence.");
                    Execute(cs,"GRANT VIEW DEFINITION TO [QA_ImportMarkerReader]; GRANT SELECT ON dbo.__MigrationHistory TO [QA_ImportMarkerReader]; GRANT SELECT ON dbo.AdminStudentImportJobs TO [QA_ImportMarkerReader];");
                    Assert.That(ImpersonatedMode(cs),Is.EqualTo(AdminImportMode.Legacy));
                    // Actual legacy parse and account insertion; marker becomes
                    // active after preview/prepare but before the actual SQL write.
                    var a=Owner(cs,seed.School,seed.Year);var owner=SessionOwner(cs,a);
                    byte[] bytes=Workbook(Rows(2,seed.Prefix+"legacy.",new[]{seed.Class}));
                    using(var db=Open(cs))using(var input=new MemoryStream(bytes,false))
                    {
                        var result=await new AdminUserImportService(db).ExecuteAsync(input,"synthetic.xlsx",seed.School,seed.Year,owner,
                            (processed,total,created,errors)=>{if(processed==0&&!marker){SyntheticMarker(cs,true);marker=true;}},CancellationToken.None);
                        Assert.That(result.IsSuccess,Is.False);
                    }
                    Assert.That(HandoffUsers(cs,seed.Prefix+"legacy."),Is.Zero);
                    Assert.That(Mode(cs),Is.EqualTo(AdminImportMode.Paused));Assert.That(ImpersonatedMode(cs),Is.EqualTo(AdminImportMode.Paused));
                    flag="true";Assert.That(Mode(cs),Is.EqualTo(AdminImportMode.Enabled));
                    Execute(cs,"REVOKE VIEW DEFINITION FROM [QA_ImportMarkerReader];");
                    Assert.That(ImpersonatedMode(cs),Is.EqualTo(AdminImportMode.Blocked));
                    Execute(cs,"GRANT VIEW DEFINITION TO [QA_ImportMarkerReader];");
                    flag=null;Assert.That(Mode(cs),Is.EqualTo(AdminImportMode.Paused),"Marker survives false/missing flag.");
                    using(var c=new SqlConnection(cs)){c.Open();using(var tx=c.BeginTransaction())using(var cmd=c.CreateCommand())
                    {
                        cmd.Transaction=tx;cmd.CommandText="DELETE dbo.__MigrationHistory WHERE MigrationId=N'202612261605000_AddDurableStudentImportJobs' AND ContextKey=N'itexam_v2.Migrations.Configuration';";
                        Assert.That(cmd.ExecuteNonQuery(),Is.EqualTo(1));Assert.That(AdminImportGate.Inside(c,tx),Is.EqualTo(AdminImportMode.Blocked));tx.Rollback();
                    }}
                    // Same application lock cannot be acquired exclusively
                    // by another transaction while admission holds shared.
                    using(var first=new SqlConnection(cs))using(var second=new SqlConnection(cs))
                    {
                        first.Open();second.Open();using(var t1=first.BeginTransaction())using(var t2=second.BeginTransaction())
                        using(var cmd=second.CreateCommand())
                        {
                            Assert.That(AdminImportGate.Inside(first,t1),Is.EqualTo(AdminImportMode.Paused));
                            cmd.Transaction=t2;cmd.CommandText=@"DECLARE @rc int;EXEC @rc=sys.sp_getapplock @Resource=@r,
@LockMode='Exclusive',@LockOwner='Transaction',@DbPrincipal='public',@LockTimeout=0;SELECT @rc;";
                            cmd.Parameters.AddWithValue("@r",AdminImportGate.ActivationLock);
                            Assert.That((int)cmd.ExecuteScalar(),Is.LessThan(0));t2.Rollback();t1.Commit();
                        }
                    }
                }
                finally
                {
                    if(marker){SyntheticMarker(cs,false);marker=false;}
                    Execute(cs,"DROP USER [QA_ImportMarkerReader];");
                }
                Assert.That(Mode(cs),Is.EqualTo(AdminImportMode.Legacy));
            }
            finally{if(marker)SyntheticMarker(cs,false);AdminImportGate.ReadSetting=read;}
            TestContext.Progress.WriteLine("Private SQL marker: known absence legacy, flag-alone deny, visibility fail closed, marker false/absent flag paused, shared lock blocks exclusive; legacy actual insert fenced after prepare.");
        }

        [Test]
        public async Task DurableImportServerReplayAndReceiptReproveCurrentAccountScopeAndKey()
        {
            string cs=Stage2Fixture("Http");var seed=new WakeSeed(cs);var read=AdminImportGate.ReadSetting;string flag="true";
            AdminImportGate.ReadSetting=()=>flag;bool marker=false;
            try
            {
                var old=Owner(cs,seed.School,seed.Year);var owner=SessionOwner(cs,old);string session=Guid.NewGuid().ToString("N");
                var a=AdminImportDurableService.Authority(owner,session,seed.School,seed.Year);
                Assert.That(a!=null&&AdminImportDurableService.Authority(owner,session,seed.School+999,seed.Year)==null,Is.True);
                var rows=Rows(53,seed.Prefix+"route.",new[]{seed.Class});rows[1][4]="";rows[51][4]="";
                byte[] workbook=Workbook(rows);
                using(var db=Open(cs))using(var input=new MemoryStream(workbook,false))
                    Assert.That((await new AdminImportDurableService(db).Preview(input,"synthetic.xlsx",a,CancellationToken.None)).IsSuccess,Is.False);
                SyntheticMarker(cs,true);marker=true;
                string ticket;
                using(var db=Open(cs))using(var input=new MemoryStream(workbook,false))
                {
                    var p=await new AdminImportDurableService(db).Preview(input,"synthetic.xlsx",a,CancellationToken.None);
                    Assert.That(p.IsSuccess&&p.Data.TotalRows==53&&p.Data.ValidRows==51&&p.Data.ErrorRows==2&&p.Data.Rows.All(x=>x.ActivationCode==null),Is.True);
                    ticket=p.Data.Ticket;
                }
                Func<ImportLedgerAuthority,byte[],string,Task<model_Result<Guid>>> start=async (who,body,opaque)=>
                {using(var db=Open(cs))using(var input=new MemoryStream(body,false))return await new AdminImportDurableService(db).Start(input,"synthetic.xlsx",opaque,who,CancellationToken.None);};
                var admitted=await start(a,workbook,ticket);Assert.That(admitted.IsSuccess,Is.True);Guid id=admitted.Data;
                Assert.That(Wake(cs).RunOnce(CancellationToken.None).State,Is.EqualTo(ImportWakeState.Progress));
                AssertCounts(cs,id,49,1,0,3);
                var changed=(byte[])workbook.Clone();changed[changed.Length-1]^=1;
                Assert.That((await start(a,changed,ticket)).IsSuccess,Is.False);
                var other=AdminImportDurableService.Authority(SessionOwner(cs,Owner(cs,seed.School,seed.Year)),Guid.NewGuid().ToString("N"),seed.School,seed.Year);
                Assert.That((await start(other,workbook,ticket)).IsSuccess,Is.False);
                // Reparse would now report existing usernames. Exact authenticated
                // existing nonce instead wins, without a new admission/hash.
                var replay=await start(a,workbook,ticket);
                Assert.That(replay.IsSuccess&&replay.Data==id,Is.True);
                using(var db=Open(cs))Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs WHERE OwnerUserId=@p0",a.OwnerId).Single(),Is.EqualTo(1));
                flag=null;Assert.That(Mode(cs),Is.EqualTo(AdminImportMode.Paused));
                Assert.That((await start(a,workbook,ticket)).Data,Is.EqualTo(id));
                using(var db=Open(cs))using(var input=new MemoryStream(workbook,false))
                    Assert.That((await new AdminImportDurableService(db).Preview(input,"synthetic.xlsx",a,CancellationToken.None)).IsSuccess,Is.False);
                await Task.Delay(1500);Assert.That(Wake(cs).RunOnce(CancellationToken.None).State,Is.EqualTo(ImportWakeState.Completed));
                AssertCounts(cs,id,51,2,0,0);

                AdminImportDurableProgress progress;byte[] excel;
                using(var db=Open(cs))
                {
                    var svc=new AdminImportDurableService(db);
                    progress=svc.Progress(id,a);var current=svc.Progress(null,a);
                    Assert.That(progress!=null&&progress.IsTerminal&&progress.CanDownload&&!progress.CanCancel&&progress.Created==51&&progress.Errors==2&&current.Id==id,Is.True);
                    Assert.That(svc.Progress(id,other)==null&&!svc.Cancel(id,other)&&svc.Download(id,other)==null,Is.True);
                    string json=JsonConvert.SerializeObject(progress);
                    Assert.That(!json.Contains(seed.Prefix)&&!json.Contains("ActivationCode")&&!json.Contains("Ticket")&&!json.Contains("Cipher"),Is.True);
                    excel=svc.Download(id,a);
                }
                Assert.That(excel!=null,Is.True,"Exact terminal same-session keys and account hashes.");
                var recorded=HandoffRows(cs,id).Where(x=>x.Outcome==1).ToArray();
                using(var ms=new MemoryStream(excel,false))using(var wb=new XLWorkbook(ms))
                {
                    var codes=wb.Worksheet("MaKichHoat");Assert.That(codes.Cell(1,5).GetString(),Is.EqualTo("Mã kích hoạt"));
                    Assert.That(codes.LastRowUsed().RowNumber(),Is.EqualTo(52));
                    for(int i=0;i<recorded.Length;i++)
                    {
                        string code=codes.Cell(i+2,5).GetString();
                        Assert.That(code.Length>0&&PasswordHasherHelper.VerifyPassword(AccountActivation.Normalize(code),recorded[i].ActivationHash),Is.True);
                    }
                    Assert.That(wb.Worksheet("TrangThai").LastRowUsed().RowNumber(),Is.EqualTo(54));
                }
                Array.Clear(excel,0,excel.Length);
                // Existing code reset, consumed, deactivated, transferred to
                // another class, or deleted: old code must never be returned.
                Execute(cs,"UPDATE dbo.Users SET ActivationCodeHash=@hash WHERE Id=@id;",
                    new SqlParameter("@hash",AccountActivation.HashCode(AccountActivation.GenerateCode())),new SqlParameter("@id",recorded[0].UserId.Value));
                Execute(cs,"UPDATE dbo.Users SET ActivationCodeHash=NULL WHERE Id=@id;",new SqlParameter("@id",recorded[1].UserId.Value));
                Execute(cs,"UPDATE dbo.Users SET IsActive=0 WHERE Id=@id;",new SqlParameter("@id",recorded[2].UserId.Value));
                int cid;
                using(var db=Open(cs)){var c=new SchoolClass{SchoolId=seed.School,SchoolYear=seed.Year,ClassName="Receipt stale "+Guid.NewGuid().ToString("N").Substring(0,8),Grade=GradeLevel.Grade6,IsActive=true};db.Classes.Add(c);db.SaveChanges();cid=c.Id;}
                Execute(cs,"UPDATE dbo.Users SET ClassId=@class WHERE Id=@id;",new SqlParameter("@class",cid),new SqlParameter("@id",recorded[3].UserId.Value));
                Execute(cs,"DELETE dbo.Users WHERE Id=@id;",new SqlParameter("@id",recorded[4].UserId.Value));
                using(var db=Open(cs))excel=new AdminImportDurableService(db).Download(id,a);
                Assert.That(excel!=null,Is.True);
                using(var ms=new MemoryStream(excel,false))using(var wb=new XLWorkbook(ms))
                {
                    var codes=wb.Worksheet("MaKichHoat");
                    for(int i=0;i<5;i++)Assert.That(Enumerable.Range(1,5).All(c=>codes.Cell(i+2,c).GetString()==""),Is.True);
                    Assert.That(codes.Cell(7,5).GetString().Length>0,Is.True);
                    Assert.That(wb.Worksheet("TrangThai").RowsUsed().Count(r=>r.Cell(4).GetString()=="Mã không còn hợp lệ"),Is.EqualTo(5));
                }
                Array.Clear(excel,0,excel.Length);
                // Tamper one protected result without any plaintext; no
                // partial XLSX may issue if one key/cipher fails.
                var error=HandoffRows(cs,id).First(x=>x.Outcome==2);var original=(byte[])error.Result.Clone();var bad=(byte[])original.Clone();bad[0]^=1;
                Execute(cs,"UPDATE dbo.AdminStudentImportRows SET ResultCipher=@cipher WHERE JobId=@id AND RowOrdinal=@ordinal;",
                    new SqlParameter("@cipher",SqlDbType.VarBinary,-1){Value=bad},new SqlParameter("@id",id),new SqlParameter("@ordinal",error.Ordinal));
                using(var db=Open(cs))Assert.That(new AdminImportDurableService(db).Download(id,a)==null,Is.True);
                Execute(cs,"UPDATE dbo.AdminStudentImportRows SET ResultCipher=@cipher WHERE JobId=@id AND RowOrdinal=@ordinal;",
                    new SqlParameter("@cipher",SqlDbType.VarBinary,-1){Value=original},new SqlParameter("@id",id),new SqlParameter("@ordinal",error.Ordinal));
                // Actual age predicate in private synthetic terminal metadata.
                Execute(cs,@"DECLARE @past datetime2=DATEADD(minute,-31,SYSUTCDATETIME());
UPDATE dbo.AdminStudentImportJobs SET CreatedAtUtc=DATEADD(hour,-1,@past),DeadlineUtc=DATEADD(hour,23,@past),
CompletedAtUtc=@past,ReceiptExpiresAtUtc=DATEADD(minute,30,@past),MetadataExpiresAtUtc=DATEADD(day,7,@past)
WHERE JobId=@id;",new SqlParameter("@id",id));
                using(var db=Open(cs))
                {
                    var svc=new AdminImportDurableService(db);
                    Assert.That(!svc.Progress(id,a).CanDownload&&svc.Download(id,a)==null,Is.True);
                }
                // Reauth changed session/stamp: same authorized owner can see
                // aggregate only, not read/download/cancel old sensitive receipt.
                string stamp=Guid.NewGuid().ToString("N");
                Execute(cs,"UPDATE dbo.Users SET SecurityStamp=@stamp,ActiveSessionStamp=@stamp WHERE Id=@id;",new SqlParameter("@stamp",stamp),new SqlParameter("@id",owner.UserId));
                var reauth=AdminImportDurableService.Authority(SessionOwner(cs,a),Guid.NewGuid().ToString("N"),seed.School,seed.Year);
                using(var db=Open(cs))
                {
                    var svc=new AdminImportDurableService(db);var aggregate=svc.Progress(id,reauth);
                    Assert.That(aggregate!=null&&aggregate.Created==51&&!aggregate.CanDownload&&!aggregate.CanCancel,Is.True);
                    Assert.That(svc.Progress(id,a)==null&&svc.Download(id,a)==null&&svc.Download(id,reauth)==null&&!svc.Cancel(id,reauth),Is.True);
                }
                flag="true";
                byte[] cancelBook=Workbook(Rows(1,seed.Prefix+"cancel.",new[]{seed.Class}));string cancelTicket;
                using(var db=Open(cs))using(var input=new MemoryStream(cancelBook,false))
                {
                    var p=await new AdminImportDurableService(db).Preview(input,"synthetic.xlsx",reauth,CancellationToken.None);
                    Assert.That(p.IsSuccess,Is.True);cancelTicket=p.Data.Ticket;
                }
                var cancelJob=await start(reauth,cancelBook,cancelTicket);Assert.That(cancelJob.IsSuccess,Is.True);
                flag=null;
                using(var db=Open(cs))
                {
                    var svc=new AdminImportDurableService(db);
                    Assert.That(svc.Progress(cancelJob.Data,reauth).CanCancel&&svc.Cancel(cancelJob.Data,reauth),Is.True);
                }
                Assert.That(Wake(cs).RunOnce(CancellationToken.None).State,Is.EqualTo(ImportWakeState.Stopped));
                AssertCounts(cs,cancelJob.Data,0,0,1,0);
                Assert.That(HandoffUsers(cs,seed.Prefix),Is.EqualTo(50),"Only explicit synthetic deletion removed one account; no automatic reset/reissue.");
                SyntheticMarker(cs,false);marker=false;
                Assert.That(Mode(cs),Is.EqualTo(AdminImportMode.Blocked),"Missing marker with retained durable jobs is not legacy.");
            }
            finally{if(marker)SyntheticMarker(cs,false);AdminImportGate.ReadSetting=read;}
            TestContext.Progress.WriteLine("Private SQL server contract: exact old nonce wins after first commit, paused drain/read, aggregate-only status, authorized XLSX five columns/status, 5 stale codes redacted, unreadable receipt and reauth denied.");
        }

        [Test]
        public void DurableImportRoutesRequireAdminAndExplicitPostCsrfForSensitiveOperations()
        {
            var type=typeof(AdminManageController);
            Assert.That(type.GetCustomAttributes(typeof(CustomAuthAttribute),true).Length,Is.GreaterThan(0));
            foreach(string name in new[]{"PreviewImportUsers","ExecuteImportUsers","CancelImportUsers","ImportUsersActivationWorkbook"})
            {
                var method=type.GetMethod(name);
                Assert.That(method!=null&&method.IsDefined(typeof(HttpPostAttribute),true)&&method.IsDefined(typeof(ValidateAntiForgeryTokenAttribute),true),Is.True);
            }
            foreach(string name in new[]{"ImportUsersProgress","ImportUsersCurrent"})
                Assert.That(type.GetMethod(name).IsDefined(typeof(HttpGetAttribute),true),Is.True);
            Assert.That(AdminImportGate.Resolve(false,false,false,false,false),Is.EqualTo(AdminImportMode.Blocked));
            Assert.That(AdminImportGate.Resolve(true,false,false,false,false),Is.EqualTo(AdminImportMode.Legacy));
            Assert.That(AdminImportGate.Resolve(true,false,false,true,true),Is.EqualTo(AdminImportMode.Blocked));
            Assert.That(AdminImportGate.Resolve(true,true,false,true,false),Is.EqualTo(AdminImportMode.Blocked));
            Assert.That(AdminImportGate.Resolve(true,true,true,false,false),Is.EqualTo(AdminImportMode.Blocked));
            Assert.That(AdminImportGate.Resolve(true,true,true,true,false),Is.EqualTo(AdminImportMode.Paused));
            Assert.That(AdminImportGate.Resolve(true,true,true,true,true),Is.EqualTo(AdminImportMode.Enabled));
        }
    }
}
