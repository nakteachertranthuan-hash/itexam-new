using System;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Caching;
using System.Threading;
using System.Threading.Tasks;
using ClosedXML.Excel;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Admin;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    // Baseline characterization only. This deliberately demonstrates missing durability
    // in the current implementation, not an acceptance test for a future durable worker.
    [TestFixture, NonParallelizable]
    public sealed class AdminImportDurabilityCharacterizationTests
    {
        [Test]
        public async Task CurrentImportProgressCacheIsProcessLocalAndLostOnRecycle()
        {
            Guid firstId;
            int firstPid;
            using (var first = Child.Start("cache-seed", ""))
            {
                var seeded = await first.ReadAsync();
                Assert.That(seeded[0], Is.EqualTo("CACHE"));
                firstPid = int.Parse(seeded[1]);
                firstId = Guid.Parse(seeded[2]);
                Assert.That(seeded[3], Is.EqualTo("FOUND"));
                using (var check = Child.Start("cache-check", firstId.ToString("D")))
                {
                    var missed = await check.ReadAsync();
                    Assert.That(missed[0], Is.EqualTo("CACHE"));
                    Assert.That(int.Parse(missed[1]), Is.Not.EqualTo(firstPid));
                    Assert.That(missed[3], Is.EqualTo("MISS"));
                    check.Exit(0);
                }
                // Another actual process accepts the same synthetic owner/upload into
                // its independent registry. This does not launch an IIS worker.
                using (var second = Child.Start("cache-seed", ""))
                {
                    var alsoSeeded = await second.ReadAsync();
                    Assert.That(alsoSeeded[3], Is.EqualTo("FOUND"));
                    Assert.That(Guid.Parse(alsoSeeded[2]), Is.Not.EqualTo(firstId));
                    Assert.That(int.Parse(alsoSeeded[1]), Is.Not.EqualTo(firstPid));
                    second.Go(); second.Exit(0);
                }
                first.Go(); first.Exit(0);
            }
            // A replacement process cannot recover the terminal result of the old process.
            using (var replacement = Child.Start("cache-check", firstId.ToString("D")))
            {
                var missing = await replacement.ReadAsync();
                Assert.That(missing[3], Is.EqualTo("MISS"));
                replacement.Exit(0);
            }
            TestContext.Progress.WriteLine("BASELINE: independent OS processes do not share import progress; replacement cannot recover terminal receipt.");
        }

        [Test]
        public async Task CurrentImportConcurrentProcessesPreserveUniqueUsersButDoNotShareReceipt()
        {
            string cs = PrivateFixture();
            string prefix = "import-probe-" + Guid.NewGuid().ToString("N");
            using (var release = new EventWaitHandle(false, EventResetMode.ManualReset,
                AdminImportProcessProbe.ReleaseName(prefix), out bool createdNew))
            using (var first = Child.Start("concurrent", prefix, cs))
            using (var second = Child.Start("concurrent", prefix, cs))
            {
                Assert.That(createdNew, Is.True, "Owned fresh synthetic local process release signal.");
                var ready = await Task.WhenAll(first.ReadAsync(), second.ReadAsync());
                Assert.That(ready.Select(x => x[0]), Is.EqualTo(new[] { "READY", "READY" }));
                Assert.That(ready[0][1], Is.Not.EqualTo(ready[1][1]));
                // Both independent processes parsed and validated the same workbook
                // before either starts inserting. The SQL unique constraints arbitrate.
                release.Set();
                var done = await Task.WhenAll(first.ReadAsync(), second.ReadAsync());
                Assert.That(done.Select(x => x[0]), Is.EqualTo(new[] { "DONE", "DONE" }));
                Assert.That(done.Sum(x => int.Parse(x[2])), Is.EqualTo(2), "Exactly two accounts created in total.");
                int errors=done.Sum(x=>int.Parse(x[3]));
                if(done.All(x=>x[5]=="true")) Assert.That(errors,Is.EqualTo(2),"Both successes must account for duplicate rows.");
                else Assert.That(errors,Is.InRange(0,2),"A baseline SQL failure may leave a partial result, never a duplicate.");
                Assert.That(done.Sum(x => int.Parse(x[4])), Is.EqualTo(2), "Only original creating receipts contain matching activation codes.");
                first.Exit(0); second.Exit(0);
            }
            using (var db = AdminImportProcessProbe.Open(cs))
                Assert.That(await db.Users.CountAsync(u => u.Username.StartsWith(prefix)), Is.EqualTo(2));
            TestContext.Progress.WriteLine("BASELINE: two concurrent OS processes used SQL uniqueness, not shared admission/receipt; exactly two created; duplicate/partial result cannot create additional users.");
        }

        [Test]
        public async Task CurrentImportProcessExitAfterAccountCommitLosesActivationReceiptAndReplayCannotRecover()
        {
            string cs = PrivateFixture();
            string prefix = "import-crash-" + Guid.NewGuid().ToString("N");
            using (var crashed = Child.Start("crash-after-commit", prefix, cs))
                crashed.Exit(23); // deliberate child-only exit immediately after committed-row progress

            string[] originalHashes;
            using (var db = AdminImportProcessProbe.Open(cs))
            {
                var rows = await db.Users.AsNoTracking().Where(u => u.Username.StartsWith(prefix)).OrderBy(u => u.Username).ToListAsync();
                Assert.That(rows.Count, Is.EqualTo(2));
                Assert.That(rows.All(AccountActivation.RequiresActivation), Is.True);
                originalHashes = rows.Select(u => u.ActivationCodeHash).ToArray();
            }
            using (var replacement = Child.Start("replay", prefix, cs))
            {
                var result = await replacement.ReadAsync();
                Assert.That(result[0], Is.EqualTo("DONE"));
                Assert.That(result[2], Is.EqualTo("0"));
                Assert.That(result[3], Is.EqualTo("2"));
                Assert.That(result[4], Is.EqualTo("0"), "Replay cannot recover activation codes.");
                replacement.Exit(0);
            }
            using (var db = AdminImportProcessProbe.Open(cs))
            {
                var rows = await db.Users.AsNoTracking().Where(u => u.Username.StartsWith(prefix)).OrderBy(u => u.Username).ToListAsync();
                Assert.That(rows.Count, Is.EqualTo(2));
                Assert.That(rows.Select(u => u.ActivationCodeHash).SequenceEqual(originalHashes), Is.True,
                    "No duplicate account or regenerated activation code.");
            }
            TestContext.Progress.WriteLine("BASELINE: child exit after SQL commit before receipt; two accounts retained, replay creates zero and cannot recover codes.");
        }

        [Test]
        public async Task CurrentImportServiceHasNoMidBatchRevocationFenceAndCancellationBeforeFirstBatchDoesNotWrite()
        {
            string cs = PrivateFixture();
            string prefix = "import-revoke-" + Guid.NewGuid().ToString("N");
            using (var db = AdminImportProcessProbe.Open(cs))
            {
                var school = await db.Schools.SingleAsync();
                var target = await db.Classes.FirstAsync(c => c.SchoolId == school.Id && c.IsActive);
                var admin = new AppUser { Username=prefix+"-admin", FullName="Synthetic administrator",
                    Email=prefix+"@example.test", Role=UserRole.Admin, SchoolId=school.Id, IsActive=true };
                db.Users.Add(admin); await db.SaveChangesAsync();
                var owner = new UserSessionModel { UserId=admin.Id, Role=UserRole.Admin, SchoolId=school.Id,
                    SecurityStamp=admin.SecurityStamp };
                using (var file = AdminImportProcessProbe.Workbook(prefix, target.ClassName, target.SchoolYear))
                {
                    var result = await new AdminUserImportService(db).ExecuteAsync(file, "synthetic.xlsx",
                        school.Id, target.SchoolYear, owner, (processed,total,created,errors) =>
                        {
                            if (processed != 0) return;
                            using (var other = AdminImportProcessProbe.Open(cs))
                            {
                                var live = other.Users.Single(u => u.Id == admin.Id);
                                live.IsActive=false; live.SecurityStamp=Guid.NewGuid().ToString("N");
                                other.SaveChanges();
                            }
                        }, CancellationToken.None);
                    Assert.That(result.IsSuccess, Is.True);
                    Assert.That(result.Data.CreatedRows, Is.EqualTo(2),
                        "Characterizes existing missing batch fence; future durable worker must deny.");
                }
                // Current cancellation is application stopping, not a public job cancel endpoint.
                string cancelPrefix = "import-cancel-" + Guid.NewGuid().ToString("N");
                using (var file = AdminImportProcessProbe.Workbook(cancelPrefix, target.ClassName, target.SchoolYear))
                using (var cts = new CancellationTokenSource())
                {
                    var result = await new AdminUserImportService(db).ExecuteAsync(file, "synthetic.xlsx",
                        school.Id, target.SchoolYear, owner, (processed,total,created,errors) =>
                        { if (processed == 0) cts.Cancel(); }, cts.Token);
                    Assert.That(result.IsSuccess, Is.False);
                    Assert.That(await db.Users.CountAsync(u => u.Username.StartsWith(cancelPrefix)), Is.Zero);
                }
            }
            TestContext.Progress.WriteLine("BASELINE HOLD: revocation after preparation does not fence current worker; cancellation before first batch writes zero.");
        }

        private static string PrivateFixture()
        {
            string value = Environment.GetEnvironmentVariable("ITEXAM_USER_IMPORT_TEST_SQL");
            Assert.That(value, Is.Not.Null.And.Not.Empty);
            var sql = AdminImportProcessProbe.GuardSql(value);
            sql.InitialCatalog += "_Durability";
            string cs = sql.ConnectionString;
            new DbMigrator(new Configuration { TargetDatabase=new DbConnectionInfo(cs, "System.Data.SqlClient") }).Update();
            return cs;
        }

        private sealed class Child : IDisposable
        {
            private readonly Process _process;
            private Child(Process process) { _process=process; }
            internal static Child Start(string mode,string value,string sql=null)
            {
                string nonce=Guid.NewGuid().ToString("N");
                string assembly=typeof(AdminImportProcessProbe).Assembly.Location;
                Assert.That(Path.GetExtension(assembly), Is.EqualTo(".exe").IgnoreCase);
                Assert.That(File.Exists(assembly + ".config"), Is.True);
                // Start the exact NUnitLite test executable in a new OS process. Its
                // generated test config already contains the private EF provider.
                // Synthetic mode, nonce and IDs contain no whitespace or credentials.
                var info=new ProcessStartInfo
                {
                    FileName=assembly,
                    Arguments="--import-durability-probe "+mode+" "+nonce+" "+(string.IsNullOrEmpty(value)?"empty":value),
                    UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true,
                    RedirectStandardError=true, RedirectStandardInput=true,
                    WorkingDirectory=Path.GetDirectoryName(assembly)
                };
                info.EnvironmentVariables["ITEXAM_IMPORT_PROBE_NONCE"]=nonce;
                info.EnvironmentVariables["ITEXAM_IMPORT_PROBE_PARENT"]=Process.GetCurrentProcess().Id.ToString();
                if(sql!=null) info.EnvironmentVariables["ITEXAM_IMPORT_DURABILITY_SQL"]=sql;
                var process=Process.Start(info);
                Assert.That(process, Is.Not.Null);
                return new Child(process);
            }
            internal async Task<string[]> ReadAsync()
            {
                var read=_process.StandardOutput.ReadLineAsync();
                Assert.That(await Task.WhenAny(read,Task.Delay(TimeSpan.FromSeconds(90))), Is.SameAs(read), "Owned child output timed out.");
                string line=await read;
                Assert.That(line, Is.Not.Null, "Owned synthetic child exited without expected aggregate output: "+SafeFailure());
                return line.Split('|');
            }
            internal void Go() { _process.StandardInput.WriteLine("go"); _process.StandardInput.Flush(); }
            internal void Exit(int expected)
            {
                Assert.That(_process.WaitForExit(90000), Is.True, "Owned child exit timed out.");
                Assert.That(_process.ExitCode, Is.EqualTo(expected), "Unexpected child exit: "+SafeFailure());
            }
            private string SafeFailure()
            {
                if(!_process.HasExited) return "still-running";
                string message=_process.StandardError.ReadToEnd().Trim();
                const string prefix="Synthetic import child failed: ";
                if(message.StartsWith(prefix,StringComparison.Ordinal) && message.Length<=180 &&
                    message.Skip(prefix.Length).All(c=>char.IsLetterOrDigit(c)||c=='_'||c==':'))
                    return message;
                return "child-exit-"+_process.ExitCode;
            }
            public void Dispose()
            {
                try { if(!_process.HasExited) { _process.Kill(); _process.WaitForExit(5000); } }
                finally { _process.Dispose(); }
            }
        }
    }

    // Only callable by the owned synthetic child above. No provider, real workbook,
    // production or IIS access. Output contains only PID, synthetic GUID and counts.
    public static class AdminImportProcessProbe
    {
        internal static SqlConnectionStringBuilder GuardSql(string value)
        {
            var sql=new SqlConnectionStringBuilder(value);
            if(!string.Equals(sql.DataSource,@"(localdb)\ITExam_CI",StringComparison.OrdinalIgnoreCase) ||
                !sql.IntegratedSecurity || !sql.InitialCatalog.StartsWith("ITExam_UserImport_",StringComparison.Ordinal) ||
                !string.IsNullOrEmpty(sql.AttachDBFilename) || !string.IsNullOrEmpty(sql.FailoverPartner))
                throw new InvalidOperationException("Synthetic private LocalDB only.");
            return sql;
        }
        internal static ItExamDbContext Open(string cs)
        {
            GuardSql(cs);
            var db=new ItExamDbContext();
            db.Database.Connection.ConnectionString=cs;
            return db;
        }
        internal static string ReleaseName(string prefix) => @"Local\ITExam-Synthetic-Import-" + prefix;
        internal static Stream Workbook(string prefix,string className,string year)
        {
            var template=AdminUserImport.BuildTemplate("Synthetic school",year,
                new[]{new AdminImportTemplateClass{ClassName=className,Grade="6",SchoolYear=year}},
                new[]{new AdminImportTemplateSubject{SubjectCode="TIN",SubjectName="Synthetic subject"}});
            using(var wb=new XLWorkbook(new MemoryStream(template)))
            {
                var ws=wb.Worksheet(AdminUserImport.DataSheet);
                for(int row=0;row<2;row++)
                {
                    var values=new[]{(row+1).ToString(),"HS",prefix+"-"+row,"Synthetic student "+row,className,""};
                    for(int col=0;col<values.Length;col++) ws.Cell(row+2,col+1).SetValue(values[col]);
                }
                var result=new MemoryStream(); wb.SaveAs(result); result.Position=0; return result;
            }
        }
        public static void Run(string mode,string nonce,string value)
        {
            if(nonce!=Environment.GetEnvironmentVariable("ITEXAM_IMPORT_PROBE_NONCE") ||
                string.IsNullOrEmpty(nonce) || !int.TryParse(Environment.GetEnvironmentVariable("ITEXAM_IMPORT_PROBE_PARENT"),out int parent) ||
                parent==Process.GetCurrentProcess().Id)
                throw new InvalidOperationException("Owned child only.");
            if(mode=="cache-seed" || mode=="cache-check") { Cache(mode,value); return; }
            if(mode!="concurrent" && mode!="crash-after-commit" && mode!="replay") throw new InvalidOperationException("Unknown probe.");
            string cs=GuardSql(Environment.GetEnvironmentVariable("ITEXAM_IMPORT_DURABILITY_SQL")).ConnectionString;
            if(!value.StartsWith("import-",StringComparison.Ordinal) || value.Length>80 ||
                value.Any(c=>!(char.IsLetterOrDigit(c)||c=='-'))) throw new InvalidOperationException("Synthetic prefix only.");
            SqlProbe(mode,value,cs).GetAwaiter().GetResult();
        }
        private static void Cache(string mode,string value)
        {
            var owner=new UserSessionModel{UserId=2147483001,Role=UserRole.Admin,SchoolId=2147483002,SecurityStamp="synthetic-stamp"};
            const string session="synthetic-session";
            Guid id;
            if(mode=="cache-seed")
            {
                var upload=new AdminUserImportUpload(new byte[]{1,2},owner.SchoolId,"fixture");
                var job=new AdminUserImportJob(owner,session,upload);
                var result=new AdminImportResultViewModel{TotalRows=1,CreatedRows=1};
                result.Rows.Add(new AdminImportRowResult{Status="created",ActivationCode="synthetic-code"});
                job.Complete(model_Result<AdminImportResultViewModel>.Success(result));
                // Directly seed current private process-local cache; deliberately no IIS worker.
                var jobs=(MemoryCache)typeof(AdminUserImportJobs).GetField("Jobs",BindingFlags.NonPublic|BindingFlags.Static).GetValue(null);
                var key=(string)typeof(AdminUserImportJobs).GetMethod("Key",BindingFlags.NonPublic|BindingFlags.Static).Invoke(null,new object[]{owner.UserId});
                jobs.Set(key,job,DateTimeOffset.UtcNow.AddMinutes(1)); id=job.Id;
            }
            else id=Guid.Parse(value);
            var progress=AdminUserImportJobs.Find(id,owner,session);
            Write("CACHE",id.ToString("D"),progress?.Result?.Data?.CreatedRows==1?"FOUND":"MISS");
            if(mode=="cache-seed") Console.ReadLine();
        }
        private static async Task SqlProbe(string mode,string prefix,string cs)
        {
            using(var db=Open(cs))
            {
                var school=await db.Schools.SingleAsync();
                var target=await db.Classes.FirstAsync(c=>c.SchoolId==school.Id&&c.IsActive);
                var owner=new UserSessionModel{Role=UserRole.Admin,SchoolId=school.Id};
                using(var file=Workbook(prefix,target.ClassName,target.SchoolYear))
                {
                    var result=await new AdminUserImportService(db).ExecuteAsync(file,"synthetic.xlsx",school.Id,target.SchoolYear,owner,
                        (processed,total,created,errors)=>
                        {
                            if(mode=="concurrent" && processed==0)
                            {
                                using (var release=EventWaitHandle.OpenExisting(ReleaseName(prefix)))
                                {
                                    Write("READY");
                                    if(!release.WaitOne(TimeSpan.FromSeconds(30)))
                                        throw new TimeoutException("Owned synthetic SQL process barrier.");
                                }
                            }
                            if(mode=="crash-after-commit" && processed==2 && created==2 && errors==0)
                                Environment.Exit(23); // child-only crash after account commit and before job receipt
                        },CancellationToken.None);
                    if(result.Data==null || mode=="crash-after-commit" || (mode=="replay"&&!result.IsSuccess))
                        throw new InvalidOperationException("Unexpected synthetic import outcome.");
                    int matched=0;
                    foreach(var row in result.Data.Rows.Where(x=>x.Status=="created"))
                    {
                        var user=await db.Users.AsNoTracking().SingleAsync(u=>u.Username==row.Username);
                        if(!PasswordHasherHelper.VerifyPassword(AccountActivation.Normalize(row.ActivationCode),user.ActivationCodeHash))
                            throw new InvalidOperationException("Synthetic activation receipt mismatch.");
                        matched++;
                    }
                    Write("DONE",result.Data.CreatedRows.ToString(),result.Data.ErrorRows.ToString(),matched.ToString(),result.IsSuccess?"true":"false");
                }
            }
        }
        private static void Write(string label,params string[] values)
        {
            Console.WriteLine(string.Join("|",new[]{label,Process.GetCurrentProcess().Id.ToString()}.Concat(values)));
            Console.Out.Flush();
        }
    }
}
