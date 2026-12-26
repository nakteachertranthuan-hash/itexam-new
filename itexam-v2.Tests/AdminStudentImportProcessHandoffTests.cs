using System;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Migrations;
using itexam_v2.Services.Admin;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    public sealed partial class AdminStudentImportBatchLifecycleTests
    {
        private const string HandoffPrefix="ITExam-Synthetic-Import-Handoff-";
        private static string HandoffSql()
        {
            var sql=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ITEXAM_USER_IMPORT_TEST_SQL"));
            if(!string.Equals(sql.DataSource,@"(localdb)\ITExam_CI",StringComparison.OrdinalIgnoreCase)||
                !sql.IntegratedSecurity||!sql.InitialCatalog.StartsWith("ITExam_UserImport_",StringComparison.Ordinal)||
                sql.InitialCatalog.Length>80||!sql.InitialCatalog.All(c=>char.IsLetterOrDigit(c)||c=='_')||
                !string.IsNullOrEmpty(sql.AttachDBFilename)||!string.IsNullOrEmpty(sql.FailoverPartner))
                throw new InvalidOperationException("Private synthetic LocalDB only.");
            sql.InitialCatalog+="_ProcessHandoff";
            return sql.ConnectionString;
        }
        private sealed class HandoffRow
        {
            public int Ordinal{get;set;} public byte Outcome{get;set;} public int? UserId{get;set;}
            public byte[] Input{get;set;} public byte[] Result{get;set;} public byte[] InputDigest{get;set;}
            public string PasswordHash{get;set;} public string ActivationHash{get;set;}
        }
        private sealed class HandoffJob
        {
            public byte State{get;set;} public int Processed{get;set;} public Guid? Lease{get;set;}
            public DateTime? LeaseUntil{get;set;} public DateTime? ReceiptUntil{get;set;}
            public long InputBytes{get;set;} public long ResultBytes{get;set;} public long Reserved{get;set;}
        }
        private static HandoffRow[] HandoffRows(string cs,Guid id)
        {
            using(var db=Open(cs))return db.Database.SqlQuery<HandoffRow>(@"SELECT CONVERT(int,r.RowOrdinal) Ordinal,r.Outcome,r.CreatedUserId UserId,
r.InputCipher [Input],r.ResultCipher [Result],r.InputCipherSha256 InputDigest,u.PasswordHash,u.ActivationCodeHash ActivationHash
FROM dbo.AdminStudentImportRows r LEFT JOIN dbo.Users u ON u.Id=r.CreatedUserId WHERE r.JobId=@p0 ORDER BY r.RowOrdinal",id).ToArray();
        }
        private static HandoffJob HandoffState(string cs,Guid id)
        {
            using(var db=Open(cs))return db.Database.SqlQuery<HandoffJob>(@"SELECT State,ProcessedRows Processed,LeaseToken Lease,LeaseUntilUtc LeaseUntil,
ReceiptExpiresAtUtc ReceiptUntil,InputCipherBytes InputBytes,ResultCipherBytes ResultBytes,ReservedCipherBytes Reserved
FROM dbo.AdminStudentImportJobs WHERE JobId=@p0",id).Single();
        }
        private static bool EqualBytes(byte[] a,byte[] b)=>a==null?b==null:b!=null&&a.SequenceEqual(b);
        private static bool EqualRows(HandoffRow[] a,HandoffRow[] b)=>a.Length==b.Length&&a.Zip(b,(x,y)=>
            x.Ordinal==y.Ordinal&&x.Outcome==y.Outcome&&x.UserId==y.UserId&&x.PasswordHash==y.PasswordHash&&x.ActivationHash==y.ActivationHash&&
            EqualBytes(x.Input,y.Input)&&EqualBytes(x.Result,y.Result)&&EqualBytes(x.InputDigest,y.InputDigest)).All(x=>x);
        private static bool EqualState(HandoffJob a,HandoffJob b)=>a.State==b.State&&a.Processed==b.Processed&&a.Lease==b.Lease&&
            a.LeaseUntil==b.LeaseUntil&&a.ReceiptUntil==b.ReceiptUntil&&a.InputBytes==b.InputBytes&&a.ResultBytes==b.ResultBytes&&a.Reserved==b.Reserved;
        private static bool LeaseExpired(string cs,Guid id,Guid lease)
        {
            using(var db=Open(cs))return db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.AdminStudentImportJobs
WHERE JobId=@p0 AND LeaseToken=@p1 AND State=1 AND LeaseUntilUtc<=SYSUTCDATETIME()",id,lease).Single()==1;
        }
        private static int HandoffUsers(string cs,string prefix)
        {using(var db=Open(cs))return db.Users.Count(u=>u.Username.StartsWith(prefix));}

        [Test]
        public async Task DurableImportSurvivesActualProcessExitAndKeyMismatchWithoutDuplicate()
        {
            string cs=HandoffSql();new DbMigrator(new Configuration{TargetDatabase=new DbConnectionInfo(cs,"System.Data.SqlClient")}).Update();
            int school;string year,cls;string prefix="handoff.qa."+Guid.NewGuid().ToString("N")+".";
            using(var db=Open(cs))
            {school=db.Schools.Single().Id;var c=db.Classes.First(x=>x.SchoolId==school&&x.IsActive);year=c.SchoolYear;cls=c.ClassName;}
            var a=Owner(cs,school,year);var rows=Rows(53,prefix,new[]{cls});rows[1][4]="";rows[51][4]="";
            var admission=await AdmitWorkbook(cs,a,rows);Guid job=admission.JobId;
            var pids=new System.Collections.Generic.HashSet<int>();
            RunHandoffChild("first",cs,a,job,Guid.Empty,false,23,pids);
            var first=HandoffState(cs,job);var firstRows=HandoffRows(cs,job);
            Assert.That(first.State==1&&first.Processed==50&&first.Lease.HasValue&&first.LeaseUntil.HasValue,Is.True);
            AssertCounts(cs,job,49,1,0,3);Assert.That(HandoffUsers(cs,prefix),Is.EqualTo(49));
            Assert.That(firstRows.Take(50).All(r=>r.Input==null&&r.Result!=null)&&firstRows.Skip(50).All(r=>r.Input!=null&&r.Result==null),Is.True);
            // Real wrong-key process reads the pending rows with the exact live lease.
            // A changed MachineKey may not turn unreadable ciphertext into an error row.
            RunHandoffChild("wrong-input",cs,a,job,first.Lease.Value,true,0,pids);
            Assert.That(EqualState(first,HandoffState(cs,job))&&EqualRows(firstRows,HandoffRows(cs,job))&&HandoffUsers(cs,prefix)==49,Is.True);
            using(var db=Open(cs))Assert.That(Store(db).Claim(job,a).HasValue,Is.False,"Live lease cannot be stolen.");
            var wait=Stopwatch.StartNew();
            while(!LeaseExpired(cs,job,first.Lease.Value)&&wait.Elapsed<TimeSpan.FromSeconds(130))await Task.Delay(300);
            Assert.That(LeaseExpired(cs,job,first.Lease.Value),Is.True,"Exact SQL clock expiry, without altering lease or clock.");
            // Replacement claims a new lease and finishes only the remaining rows.
            // Exit immediately after FINAL SQL commit, before any receipt download.
            RunHandoffChild("finish",cs,a,job,first.Lease.Value,false,23,pids);
            var terminal=HandoffState(cs,job);var terminalRows=HandoffRows(cs,job);
            Assert.That(terminal.State==2&&terminal.Processed==53&&!terminal.Lease.HasValue&&terminal.ReceiptUntil.HasValue&&terminal.InputBytes==0,Is.True);
            AssertCounts(cs,job,51,2,0,0);Assert.That(HandoffUsers(cs,prefix),Is.EqualTo(51));
            Assert.That(EqualRows(firstRows.Take(50).ToArray(),terminalRows.Take(50).ToArray()),Is.True,"First committed receipts and accounts remained byte-identical.");
            Assert.That(terminalRows.All(x=>x.Input==null&&x.Result!=null)&&terminalRows.Sum(x=>(long)x.Result.Length)==terminal.ResultBytes,Is.True);
            Assert.That(terminalRows.Where(x=>x.UserId.HasValue).Select(x=>x.UserId.Value).Distinct().Count(),Is.EqualTo(51));
            Assert.That(terminalRows.Where(x=>x.UserId.HasValue).Select(x=>x.PasswordHash).Distinct(StringComparer.Ordinal).Count(),Is.EqualTo(1));
            // Wrong-key read is fail closed, not purge or reset. Fresh same-key
            // process must decrypt every original receipt and verify code hashes.
            RunHandoffChild("wrong-result",cs,a,job,Guid.Empty,true,0,pids);
            Assert.That(EqualState(terminal,HandoffState(cs,job))&&EqualRows(terminalRows,HandoffRows(cs,job))&&HandoffUsers(cs,prefix)==51,Is.True);
            RunHandoffChild("recover",cs,a,job,Guid.Empty,false,0,pids);
            Assert.That(EqualState(terminal,HandoffState(cs,job))&&EqualRows(terminalRows,HandoffRows(cs,job))&&HandoffUsers(cs,prefix)==51,Is.True);
            Assert.That(pids.Count,Is.EqualTo(5));
            TestContext.Progress.WriteLine("Private SQL OS handoff: first 50 commit/exit; real 120s lease expiry; final 3 commit/exit; wrong MachineKey input/result denied; stable key exact 51 accounts/53 receipts recovered, no duplicate or mutation.");
        }
        private static string RandomHex()
        {
            var bytes=new byte[32];using(var rng=RandomNumberGenerator.Create())rng.GetBytes(bytes);
            try{return BitConverter.ToString(bytes).Replace("-","");}finally{Array.Clear(bytes,0,bytes.Length);}
        }
        private static void RunHandoffChild(string mode,string cs,ImportLedgerAuthority a,Guid job,Guid lease,bool wrongKey,int exit,
            System.Collections.Generic.HashSet<int> pids)
        {
            string nonce=Guid.NewGuid().ToString("N");
            string root=Path.Combine(Path.GetTempPath(),HandoffPrefix+nonce);
            Assert.That(Directory.Exists(root),Is.False);
            Directory.CreateDirectory(root);
            try
            {
                string original=typeof(AdminStudentImportBatchLifecycleTests).Assembly.Location;
                Assert.That(Path.GetExtension(original),Is.EqualTo(".exe").IgnoreCase);
                string child=Path.Combine(root,Path.GetFileName(original));
                File.Copy(original,child,false);
                foreach(string dll in Directory.EnumerateFiles(Path.GetDirectoryName(original),"*.dll",SearchOption.TopDirectoryOnly))
                    File.Copy(dll,Path.Combine(root,Path.GetFileName(dll)),false);
                var cfg=new XmlDocument{XmlResolver=null};cfg.Load(original+".config");
                var key=cfg.SelectSingleNode("/configuration/system.web/machineKey") as XmlElement;
                Assert.That(key!=null,Is.True,"Explicit synthetic CI key is required.");
                if(wrongKey){key.SetAttribute("validationKey",RandomHex());key.SetAttribute("decryptionKey",RandomHex());}
                cfg.Save(child+".config");
                using(var gate=new EventWaitHandle(false,EventResetMode.ManualReset,@"Local\"+HandoffPrefix+nonce,out bool fresh))
                {
                    Assert.That(fresh,Is.True);
                    var info=new ProcessStartInfo{FileName=child,Arguments="--import-handoff-probe "+mode+" "+nonce,
                        UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=root};
                    info.EnvironmentVariables["ITEXAM_HANDOFF_NONCE"]=nonce;
                    info.EnvironmentVariables["ITEXAM_HANDOFF_PARENT"]=Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture);
                    info.EnvironmentVariables["ITEXAM_HANDOFF_PARENT_START"]=Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture);
                    info.EnvironmentVariables["ITEXAM_HANDOFF_SQL"]=cs;
                    info.EnvironmentVariables["ITEXAM_HANDOFF_OWNER"]=a.OwnerId.ToString(CultureInfo.InvariantCulture);
                    info.EnvironmentVariables["ITEXAM_HANDOFF_SCHOOL"]=a.DestinationSchoolId.ToString(CultureInfo.InvariantCulture);
                    info.EnvironmentVariables["ITEXAM_HANDOFF_YEAR"]=a.SchoolYear;
                    info.EnvironmentVariables["ITEXAM_HANDOFF_SESSION"]=Convert.ToBase64String(a.SessionDigest);
                    info.EnvironmentVariables["ITEXAM_HANDOFF_STAMP"]=Convert.ToBase64String(a.StampDigest);
                    info.EnvironmentVariables["ITEXAM_HANDOFF_JOB"]=job.ToString("D");
                    info.EnvironmentVariables["ITEXAM_HANDOFF_LEASE"]=lease.ToString("D");
                    using(var p=Process.Start(info))
                    {
                        Assert.That(p!=null,Is.True);
                        try
                        {
                            Assert.That(p.Id!=Process.GetCurrentProcess().Id&&pids.Add(p.Id),Is.True);
                            gate.Set();
                            Assert.That(p.WaitForExit(90000),Is.True,"Owned synthetic child timed out.");
                            Assert.That(p.ExitCode,Is.EqualTo(exit),"Owned synthetic child fixed exit category.");
                            // No child output, especially no key, SQL, workbook or receipt bytes.
                            Assert.That(p.StandardOutput.ReadToEnd().Length==0&&p.StandardError.ReadToEnd().Length==0,Is.True);
                        }
                        finally{if(!p.HasExited){p.Kill();p.WaitForExit(5000);}}
                    }
                }
            }
            finally {if(Directory.Exists(root))Directory.Delete(root,true);}
            Assert.That(Directory.Exists(root),Is.False,"Owned executable/config/key copies removed.");
        }

        public static int RunHandoffProbe(string mode,string nonce)
        {
            // Only the explicitly owned synthetic child may enter this test-only
            // path. Never accept a host/catalog, file path or arbitrary callback.
            if(!Guid.TryParseExact(nonce,"N",out _)||nonce!=Environment.GetEnvironmentVariable("ITEXAM_HANDOFF_NONCE")||
                !int.TryParse(Environment.GetEnvironmentVariable("ITEXAM_HANDOFF_PARENT"),out int parent)||parent==Process.GetCurrentProcess().Id||
                !string.Equals(Path.GetDirectoryName(typeof(AdminStudentImportBatchLifecycleTests).Assembly.Location),
                    Path.Combine(Path.GetTempPath(),HandoffPrefix+nonce),StringComparison.OrdinalIgnoreCase))return 10;
            using(var parentProcess=Process.GetProcessById(parent))
            using(var gate=EventWaitHandle.OpenExisting(@"Local\"+HandoffPrefix+nonce))
                if(parentProcess.HasExited||!string.Equals(parentProcess.ProcessName,Process.GetCurrentProcess().ProcessName,StringComparison.OrdinalIgnoreCase)||
                    !long.TryParse(Environment.GetEnvironmentVariable("ITEXAM_HANDOFF_PARENT_START"),out long parentStart)||
                    parentProcess.StartTime.ToUniversalTime().Ticks!=parentStart||!gate.WaitOne(TimeSpan.FromSeconds(10)))return 11;
            string cs=HandoffSql();
            if(!string.Equals(cs,Environment.GetEnvironmentVariable("ITEXAM_HANDOFF_SQL"),StringComparison.Ordinal))return 12;
            int owner=int.Parse(Environment.GetEnvironmentVariable("ITEXAM_HANDOFF_OWNER"),CultureInfo.InvariantCulture),
                school=int.Parse(Environment.GetEnvironmentVariable("ITEXAM_HANDOFF_SCHOOL"),CultureInfo.InvariantCulture);
            var a=new ImportLedgerAuthority(owner,school,school,Environment.GetEnvironmentVariable("ITEXAM_HANDOFF_YEAR"),
                Convert.FromBase64String(Environment.GetEnvironmentVariable("ITEXAM_HANDOFF_SESSION")),
                Convert.FromBase64String(Environment.GetEnvironmentVariable("ITEXAM_HANDOFF_STAMP")));
            Guid id=Guid.Parse(Environment.GetEnvironmentVariable("ITEXAM_HANDOFF_JOB")),old=Guid.Parse(Environment.GetEnvironmentVariable("ITEXAM_HANDOFF_LEASE"));
            if(!a.IsValid||id==Guid.Empty)return 13;
            using(var db=Open(cs))
            {
                var store=Store(db);
                if(mode=="first"||mode=="finish")
                {
                    if(mode=="first"&&old!=Guid.Empty||mode=="finish"&&(old==Guid.Empty||!LeaseExpired(cs,id,old)))return 14;
                    var lease=store.Claim(id,a);
                    if(!lease.HasValue||lease==old)return 15;
                    var batch=store.PreparePendingBatch(id,lease.Value,a);
                    if(batch==null||batch.Items.Count!=(mode=="first"?50:3))return 16;
                    if(store.CommitBatchWithKnownFallback(batch).Decision!=ImportBatchDecision.Accepted)return 17;
                    Environment.Exit(23); // deliberate test child-only exit after SQL commit
                }
                if(mode=="wrong-input")
                {
                    var pending=store.ReadPendingBatch(id,old,a);
                    if(pending==null||pending.Count!=3)return 18;
                    foreach(var row in pending)
                    {
                        if(AdminStudentImportEnvelopeProtector.TryUnprotect(a.Scope(id,row.Ordinal,ImportEnvelopeKind.Input),row.Cipher,out var bytes))
                        {Array.Clear(bytes,0,bytes.Length);return 19;}
                    }
                    return store.PreparePendingBatch(id,old,a)==null?0:20;
                }
                if(mode!="wrong-result"&&mode!="recover")return 21;
                if(store.Claim(id,a).HasValue)return 22;
                var rows=HandoffRows(cs,id);
                if(rows.Length!=53)return 24;
                foreach(var row in rows)
                {
                    var receipt= row.Outcome==1?store.ReadReceipt(id,a,row.Ordinal):null;
                    var error= row.Outcome==2?store.ReadErrorReceipt(id,a,row.Ordinal):null;
                    if(mode=="wrong-result")
                    {if(receipt!=null||error!=null)return 25;continue;}
                    byte[] cipher=receipt?.Cipher??error;
                    if(!EqualBytes(cipher,row.Result)||cipher==null||!AdminStudentImportEnvelopeProtector.TryUnprotect(
                        a.Scope(id,row.Ordinal,ImportEnvelopeKind.Result),cipher,out var plain))return 26;
                    try
                    {
                        var parsed=Newtonsoft.Json.JsonConvert.DeserializeObject<AdminImportRowResult>(System.Text.Encoding.UTF8.GetString(plain));
                        if(row.Outcome==1)
                        {
                            if(receipt.CreatedUserId!=row.UserId||parsed.Status!="created"||!PasswordHasherHelper.VerifyPassword(
                                AccountActivation.Normalize(parsed.ActivationCode),row.ActivationHash))return 27;
                        }
                        else if(row.Outcome!=2||receipt!=null||parsed.Status!="error"||parsed.ActivationCode!=null||row.UserId.HasValue)return 28;
                    }
                    finally{Array.Clear(plain,0,plain.Length);}
                }
                return 0;
            }
        }
    }
}
