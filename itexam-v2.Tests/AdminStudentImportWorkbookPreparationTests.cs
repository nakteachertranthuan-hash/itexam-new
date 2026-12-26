using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClosedXML.Excel;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Admin;
using Newtonsoft.Json;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture,NonParallelizable]
    public sealed class AdminStudentImportWorkbookPreparationTests
    {
        private static byte[] Hash(string value)=>AdminStudentImportEnvelopeProtector.Digest(Encoding.UTF8.GetBytes(value));
        private static ItExamDbContext Open(string cs)
        {var db=new ItExamDbContext();db.Database.Connection.ConnectionString=cs;return db;}
        private static string Fixture()
        {
            string raw=Environment.GetEnvironmentVariable("ITEXAM_USER_IMPORT_TEST_SQL");
            Assert.That(raw,Is.Not.Null.And.Not.Empty);
            var sql=new SqlConnectionStringBuilder(raw);
            Assert.That(sql.DataSource,Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity,Is.True);
            Assert.That(sql.InitialCatalog,Does.StartWith("ITExam_UserImport_"));
            Assert.That(sql.AttachDBFilename,Is.Empty);Assert.That(sql.FailoverPartner,Is.Empty);
            sql.InitialCatalog+="_WorkbookCanonical";
            new DbMigrator(new Configuration{TargetDatabase=new DbConnectionInfo(sql.ConnectionString,"System.Data.SqlClient")}).Update();
            return sql.ConnectionString;
        }
        private static byte[] Workbook(IReadOnlyList<string[]> rows,string title="Synthetic workbook",int firstPhysicalRow=2)
        {
            using(var wb=new XLWorkbook())
            {
                wb.Properties.Title=title;
                var ws=wb.Worksheets.Add(AdminUserImport.DataSheet);
                for(int i=0;i<AdminUserImport.Headers.Length;i++)ws.Cell(1,i+1).Value=AdminUserImport.Headers[i];
                for(int i=0;i<rows.Count;i++)
                    for(int j=0;j<rows[i].Length;j++)ws.Cell(firstPhysicalRow+i,j+1).SetValue(rows[i][j]??"");
                using(var m=new MemoryStream()){wb.SaveAs(m);return m.ToArray();}
            }
        }
        private static void SameResult(AdminImportRowResult a,AdminImportRowResult b,int ordinal)
        {
            Assert.That(a.RowNumber==b.RowNumber&&a.Role==b.Role&&a.Username==b.Username&&a.FullName==b.FullName&&
                a.ClassOrSubject==b.ClassOrSubject&&a.Status==b.Status&&a.Message==b.Message&&a.ActivationCode==b.ActivationCode,
                Is.True,"Exact localized row result parity at ordinal "+ordinal);
        }
        private static void SameIdentity(AdminImportRowResult a,AdminImportRowResult b,int ordinal)
        {
            Assert.That(a.RowNumber==b.RowNumber&&a.Role==b.Role&&a.Username==b.Username&&a.FullName==b.FullName&&
                a.ClassOrSubject==b.ClassOrSubject,Is.True,"Exact valid row identity parity at ordinal "+ordinal);
        }
        private sealed class NonSeekable : Stream
        {
            private readonly byte[] _bytes;private readonly long _length;internal long BytesRead{get;private set;}
            internal NonSeekable(byte[] bytes){_bytes=bytes;_length=bytes.Length;}
            internal NonSeekable(long length){_length=length;}
            public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>false;
            public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
            public override int Read(byte[] buffer,int offset,int count)
            {int n=(int)Math.Min(count,_length-BytesRead);if(n<=0)return 0;if(_bytes!=null)Buffer.BlockCopy(_bytes,(int)BytesRead,buffer,offset,n);else Array.Clear(buffer,offset,n);BytesRead+=n;return n;}
            public override void Flush()=>throw new NotSupportedException();
            public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
            public override void SetLength(long value)=>throw new NotSupportedException();
            public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        }
        private static byte[] OverExpandedZip()
        {
            using(var m=new MemoryStream())
            {
                using(var zip=new ZipArchive(m,ZipArchiveMode.Create,true))
                {
                    var entry=zip.CreateEntry("synthetic-large.xml",CompressionLevel.Optimal);
                    using(var stream=entry.Open())
                    {
                        var chunk=new byte[65536];long left=AdminUserImport.MaxUncompressedBytes+1;
                        while(left>0){int n=(int)Math.Min(left,chunk.Length);stream.Write(chunk,0,n);left-=n;}
                    }
                }
                return m.ToArray();
            }
        }
        private static IReadOnlyList<string[]> Pupils(int count,string prefix,string[] classes)
        {
            return Enumerable.Range(1,count).Select(i=>new[]{i.ToString(),"HS",prefix+i,"Học sinh mô phỏng "+i,classes[(i-1)%classes.Length],""}).ToArray();
        }

        [Test]
        public async Task DurableWorkbookParserBindsRealSynthetic999Across29And1000MixedRows()
        {
            string cs=Fixture();int school;string year;string subject;int ownerId;string stamp=Guid.NewGuid().ToString("N");
            string[] classes=Enumerable.Range(1,29).Select(i=>"QA lớp "+i).ToArray();
            string firstClass=classes[0]; // EF6 requires a captured scalar, not ArrayIndex
            string prefix="qa.workbook."+Guid.NewGuid().ToString("N")+".";
            using(var db=Open(cs))
            {
                school=db.Schools.Single().Id;year=db.Classes.First(c=>c.SchoolId==school&&c.IsActive).SchoolYear;
                subject=db.Subjects.First(x=>x.IsActive).SubjectCode;
                foreach(string name in classes)db.Classes.Add(new SchoolClass{SchoolId=school,ClassName=name,Grade=GradeLevel.Grade6,SchoolYear=year,IsActive=true});
                var owner=new AppUser{Username=prefix+"owner",FullName="Synthetic admin",Email=prefix+"owner@example.test",Role=UserRole.Admin,
                    SchoolId=school,SecurityStamp=stamp,ActiveSessionStamp=stamp,ActiveSessionLastActivityAt=DateTime.UtcNow.AddHours(-3)};
                db.Users.Add(owner);db.SaveChanges();ownerId=owner.Id;
            }
            var authority=new ImportLedgerAuthority(ownerId,school,school," "+year+" ",Hash("synthetic session"),Hash(stamp));
            Assert.That(authority.SchoolYear,Is.EqualTo(year));
            var session=new UserSessionModel{UserId=ownerId,Role=UserRole.Admin,SchoolId=school};
            var pupils=Pupils(999,prefix+"p.",classes);
            var mixed=Pupils(1000,prefix+"m.",classes).Select(x=>(string[])x.Clone()).ToArray();
            mixed[1][1]="unknown";mixed[2][2]="";mixed[3][2]="invalid username";mixed[4][2]=mixed[0][2];
            mixed[5][3]="";mixed[6][3]=new string('ậ',151);mixed[7][4]="";mixed[8][4]="Lớp không tồn tại";
            mixed[9][1]="GV";mixed[9][4]="";mixed[9][5]="";mixed[10][1]="GV";mixed[10][4]="";mixed[10][5]="missing-subject";
            mixed[11][1]="Giáo viên";mixed[11][4]="";mixed[11][5]=subject;
            mixed[12][3]="  Họ   và tên  ";
            // Existing synthetic account validation case (no real data).
            using(var db=Open(cs))
            {
                db.Users.Add(new AppUser{Username=mixed[13][2],FullName="Synthetic existing pupil",Email=prefix+"existing@example.test",
                    Role=UserRole.Student,SchoolId=school,ClassId=db.Classes.First(c=>c.SchoolId==school&&c.ClassName==firstClass).Id});
                db.SaveChanges();
            }
            byte[] bytes999=Workbook(pupils),bytes1000=Workbook(mixed);
            byte[] ticket1000=null;int initialUsers;DateTime? initialActivity;IReadOnlyList<AdminImportRowResult> baseline1000=null;
            using(var db=Open(cs))
            {
                initialUsers=db.Users.Count();initialActivity=db.Users.Single(u=>u.Id==ownerId).ActiveSessionLastActivityAt;
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs").Single(),Is.Zero);
            }
            foreach(var fixture in new[]{new{Bytes=bytes999,Count=999},new{Bytes=bytes1000,Count=1000}})
            {
                using(var db=Open(cs))
                {
                    var legacy=new AdminUserImportService(db);
                    var parser=new AdminStudentImportWorkbookPreparation(db);
                    model_Result<AdminImportResultViewModel> old;
                    using(var m=new MemoryStream(fixture.Bytes,false))old=await legacy.PreviewAsync(m,"synthetic.xlsx",school,year,session);
                    Assert.That(old.IsSuccess,Is.True);
                    model_Result<ImportWorkbookPreview> preview;
                    using(var m=new NonSeekable(fixture.Bytes))preview=await parser.PreviewAsync(m,"synthetic.xlsx",authority,CancellationToken.None);
                    Assert.That(preview.IsSuccess,Is.True);
                    Assert.That(preview.Data.Rows.Count,Is.EqualTo(fixture.Count));
                    Assert.That(old.Data.Rows.Count,Is.EqualTo(fixture.Count));
                    for(int i=0;i<fixture.Count;i++)SameResult(old.Data.Rows[i],preview.Data.Rows[i],i+1);
                    if(fixture.Count==999)
                    {
                        Assert.That(old.Data.ErrorRows,Is.Zero);
                        Assert.That(old.Data.Rows.Select(r=>r.ClassOrSubject).Distinct().Count(),Is.EqualTo(29));
                    }
                    else
                    {
                        Assert.That(old.Data.ErrorRows,Is.GreaterThanOrEqualTo(11));
                        Assert.That(old.Data.Rows.Any(r=>r.Role=="Giáo viên"&&r.Status=="valid"),Is.True);
                        ticket1000=preview.Data.Ticket;baseline1000=preview.Data.Rows;
                    }
                    model_Result<PreparedImportAdmission> result;
                    using(var m=new MemoryStream(fixture.Bytes,false))
                        result=await parser.PrepareAsync(m,"synthetic.xlsx",authority,preview.Data.Ticket,CancellationToken.None);
                    Assert.That(result.IsSuccess,Is.True);
                    var prepared=result.Data;
                    Assert.That(prepared.Rows.Count,Is.EqualTo(fixture.Count));
                    Assert.That(AdminStudentImportEnvelopeProtector.SameDigest(prepared.WorkbookDigest,AdminStudentImportEnvelopeProtector.Digest(fixture.Bytes)),Is.True);
                    long cipherBytes=0,reserved=0;int errorCount=0;string jobHash=null;
                    for(int i=0;i<prepared.Rows.Count;i++)
                    {
                        var item=prepared.Rows[i];var expected=old.Data.Rows[i];int ordinal=i+1;
                        Assert.That(item.Ordinal,Is.EqualTo(ordinal));
                        cipherBytes+=item.Cipher.Length;reserved+=item.Cipher.Length+(long)item.ResultReservation;
                        Assert.That(AdminStudentImportEnvelopeProtector.TryUnprotect(authority.Scope(prepared.JobId,ordinal,ImportEnvelopeKind.Input),
                            item.Cipher,out var plain),Is.True);
                        Assert.That(ImportPendingFrame.TryDecode(plain,out var canonical,out var defaultHash),Is.True);Array.Clear(plain,0,plain.Length);
                        Assert.That((defaultHash==null)==canonical.IsError,Is.True);
                        if(!canonical.IsError){if(jobHash==null)jobHash=defaultHash;Assert.That(defaultHash==jobHash,Is.True);}
                        Assert.That(canonical.DisplayRow,Is.EqualTo(expected.RowNumber));Assert.That(canonical.IsError,Is.EqualTo(expected.Status=="error"));
                        if(canonical.IsError)
                        {
                            errorCount++;var pending=new PendingImportRow(prepared.JobId,Guid.NewGuid(),authority,ordinal,item.Cipher,
                                AdminStudentImportEnvelopeProtector.Digest(item.Cipher));
                            Assert.That(PreparedImportRow.TryCreate(pending,out _),Is.False);
                            Assert.That(PreparedImportErrorRow.TryCreate(pending,out var error),Is.True);
                            Assert.That(error.ReceiptCipher.Length,Is.LessThanOrEqualTo(item.ResultReservation));
                            Assert.That(AdminStudentImportEnvelopeProtector.TryUnprotect(authority.Scope(prepared.JobId,ordinal,ImportEnvelopeKind.Result),
                                error.ReceiptCipher,out var exact),Is.True);
                            var decoded=JsonConvert.DeserializeObject<AdminImportRowResult>(Encoding.UTF8.GetString(exact));Array.Clear(exact,0,exact.Length);
                            SameResult(expected,decoded,ordinal);Assert.That(decoded.ActivationCode,Is.Null);
                        }
                        else SameIdentity(expected,canonical.Receipt("AAAAA-AAAAA"),ordinal);
                    }
                    Assert.That(errorCount,Is.EqualTo(old.Data.ErrorRows));
                    Assert.That(reserved,Is.EqualTo(prepared.ReservedBytes));
                    Assert.That(reserved,Is.LessThanOrEqualTo(AdminStudentImportLedgerStore.MaxJobBytes));
                    Assert.That(preview.Data.CompressedBytes,Is.EqualTo(fixture.Bytes.Length));
                    Assert.That(preview.Data.CompressedBytes,Is.LessThanOrEqualTo(AdminUserImport.MaxFileBytes));
                    Assert.That(preview.Data.ExpandedBytes,Is.LessThanOrEqualTo(AdminUserImport.MaxUncompressedBytes));
                    TestContext.Progress.WriteLine("Synthetic XLSX "+fixture.Count+" rows; compressed="+preview.Data.CompressedBytes+
                        "; expanded="+preview.Data.ExpandedBytes+"; input cipher="+cipherBytes+"; reservation="+reserved+"; exact errors="+errorCount);
                }
            }
            // Same displayed rows, different exact workbook bytes, must not replay.
            var changedBytes=Workbook(mixed,"Different synthetic metadata");
            Assert.That(AdminStudentImportEnvelopeProtector.SameDigest(AdminStudentImportEnvelopeProtector.Digest(bytes1000),AdminStudentImportEnvelopeProtector.Digest(changedBytes)),Is.False);
            using(var db=Open(cs))
            {
                var parser=new AdminStudentImportWorkbookPreparation(db);
                using(var m=new MemoryStream(changedBytes,false))
                {
                    var changedPreview=await parser.PreviewAsync(m,"synthetic.xlsx",authority,CancellationToken.None);
                    Assert.That(changedPreview.IsSuccess,Is.True);Assert.That(changedPreview.Data.Rows.Count,Is.EqualTo(1000));
                    for(int i=0;i<1000;i++)SameResult(baseline1000[i],changedPreview.Data.Rows[i],i+1);
                }
                using(var m=new MemoryStream(changedBytes,false))
                {
                    var changed=await parser.PrepareAsync(m,"synthetic.xlsx",authority,ticket1000,CancellationToken.None);
                    Assert.That(changed.IsSuccess,Is.False);
                }
                Assert.That(db.Users.Count(),Is.EqualTo(initialUsers));
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs").Single(),Is.Zero);
                // Simulate a synthetic concurrent username after preview: fresh validation
                // changes exact canonical validity, old ticket must not accept new result.
                db.Users.Add(new AppUser{Username=mixed[0][2],FullName="Synthetic raced pupil",Email=prefix+"race@example.test",Role=UserRole.Student,
                    SchoolId=school,ClassId=db.Classes.First(c=>c.SchoolId==school&&c.ClassName==firstClass).Id});db.SaveChanges();
                using(var m=new MemoryStream(bytes1000,false))
                    Assert.That((await parser.PrepareAsync(m,"synthetic.xlsx",authority,ticket1000,CancellationToken.None)).IsSuccess,Is.False);
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs").Single(),Is.Zero);
                Assert.That(db.Users.Count(),Is.EqualTo(initialUsers+1));

                using(var m=new NonSeekable(AdminUserImport.MaxFileBytes+1024L))
                {
                    Assert.That((await parser.PreviewAsync(m,"synthetic.xlsx",authority,CancellationToken.None)).IsSuccess,Is.False);
                    Assert.That(m.BytesRead,Is.LessThanOrEqualTo(AdminUserImport.MaxFileBytes+1L));
                }
                var zip=OverExpandedZip();Assert.That(zip.Length,Is.LessThan(AdminUserImport.MaxFileBytes));
                using(var m=new MemoryStream(zip,false))
                    Assert.That((await parser.PreviewAsync(m,"synthetic.xlsx",authority,CancellationToken.None)).IsSuccess,Is.False);
                var sparse=Workbook(new[]{pupils[0]},firstPhysicalRow:10002);
                using(var m=new MemoryStream(sparse,false))
                    Assert.That((await parser.PreviewAsync(m,"synthetic.xlsx",authority,CancellationToken.None)).IsSuccess,Is.False);
                var tooMany=Workbook(Pupils(1001,prefix+"overflow.",classes));
                using(var m=new MemoryStream(tooMany,false))
                    Assert.That((await parser.PreviewAsync(m,"synthetic.xlsx",authority,CancellationToken.None)).IsSuccess,Is.False);
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs").Single(),Is.Zero);
                Assert.That(db.Users.Count(),Is.EqualTo(initialUsers+1));
                var overField=(string[])pupils[0].Clone();overField[2]=new string('x',5000);
                var overFieldBytes=Workbook(new[]{overField});
                using(var m=new MemoryStream(overFieldBytes,false))
                {
                    var old=await new AdminUserImportService(db).PreviewAsync(m,"synthetic.xlsx",school,year,session);
                    Assert.That(old.IsSuccess,Is.True);Assert.That(old.Data.ErrorRows,Is.EqualTo(1));
                }
                using(var m=new MemoryStream(overFieldBytes,false))
                {
                    var rejected=await parser.PreviewAsync(m,"synthetic.xlsx",authority,CancellationToken.None);
                    Assert.That(rejected.IsSuccess,Is.False);
                    Assert.That(rejected.Message,Does.Contain("vượt giới hạn dữ liệu được bảo vệ"));
                }
                Assert.That(db.Users.AsNoTracking().Single(u=>u.Id==ownerId).ActiveSessionLastActivityAt,Is.EqualTo(initialActivity));
                // Revocation read-only gate: no auth touch or scope substitution.
                db.Database.ExecuteSqlCommand("UPDATE dbo.Users SET SecurityStamp=@p0,ActiveSessionStamp=NULL WHERE Id=@p1",Guid.NewGuid().ToString("N"),ownerId);
                using(var m=new MemoryStream(bytes999,false))
                    Assert.That((await parser.PreviewAsync(m,"synthetic.xlsx",authority,CancellationToken.None)).IsSuccess,Is.False);
            }
        }
    }
}
