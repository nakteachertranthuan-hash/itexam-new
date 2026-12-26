using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClosedXML.Excel;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using Newtonsoft.Json.Linq;

namespace itexam_v2.Services.Admin
{
    internal enum ImportReplayDecision { Missing, Existing, Denied, Unknown }
    internal sealed class ImportReplayLookup
    {
        internal ImportReplayDecision Decision{get;private set;}
        internal Guid Id{get;private set;}
        internal ImportReplayLookup(ImportReplayDecision decision,Guid id=default(Guid)){Decision=decision;Id=id;}
    }
    // Public JSON shape is aggregate-only; no workbook, row content,
    // activation code, raw session/stamp or protected bytes.
    public sealed class AdminImportDurableProgress
    {
        public string Protocol{get;set;} public Guid Id{get;set;}
        public int Total{get;set;} public int Processed{get;set;} public int Created{get;set;}
        public int Errors{get;set;} public int Stopped{get;set;}
        public bool IsTerminal{get;set;} public bool CanCancel{get;set;} public bool CanDownload{get;set;}
        public string State{get;set;}
    }
    public sealed class AdminImportDurablePreview
    {
        public string Protocol{get;set;} public string Ticket{get;set;}
        public int TotalRows{get;set;} public int ValidRows{get;set;} public int ErrorRows{get;set;}
        public IReadOnlyList<AdminImportRowResult> Rows{get;set;}
    }
    internal sealed class ImportDownloadRow
    {
        internal int Ordinal;internal byte Outcome;internal int? UserId;internal byte[] Cipher;
        internal bool Active,ClassActive,SubjectActive;
        internal int? School,Class,Subject,ClassSchool;
        internal int Role;internal string Username,Name,Stamp,CodeHash,ClassName,ClassYear,SubjectCode;
    }
    internal sealed class ImportDownloadSnapshot
    {
        internal DateTime ReceiptUntil;internal ImportDownloadRow[] Rows;
    }
    internal sealed partial class AdminStudentImportLedgerStore
    {
        internal ImportReplayLookup FindActivatedReplay(ImportReplayTicket ticket)
        {
            if(ticket==null||ticket.Authority?.IsValid!=true)return new ImportReplayLookup(ImportReplayDecision.Denied);
            var a=ticket.Authority;
            return Owned((c,t)=>{
                if(!AdminImportGate.Readable(AdminImportGate.Inside(c,t))||!OwnerCurrent(c,t,a)||!DestinationCurrent(c,t,a))
                    return new ImportReplayLookup(ImportReplayDecision.Denied);
                var now=(DateTime)Scalar(c,t,"SELECT SYSUTCDATETIME()");
                if(now.Ticks<ticket.IssuedUtc.Ticks||now.Ticks>=ticket.ExpiresUtc.Ticks)return new ImportReplayLookup(ImportReplayDecision.Denied);
                var j=ReadJob(c,t,null,a.OwnerId,ticket.Nonce);
                if(j==null)return new ImportReplayLookup(ImportReplayDecision.Missing);
                return Matches(j,a)&&j.Total==ticket.Count&&Reconciled(c,t,j.Id)&&
                    AdminStudentImportEnvelopeProtector.SameDigest(j.Workbook,ticket.WorkbookDigest)
                    ?new ImportReplayLookup(ImportReplayDecision.Existing,j.Id):new ImportReplayLookup(ImportReplayDecision.Denied);
            },new ImportReplayLookup(ImportReplayDecision.Unknown));
        }
        private static bool SameCurrentScope(Job j,ImportLedgerAuthority a)=>j!=null&&j.Owner==a.OwnerId&&j.OwnerSchool==a.OwnerSchoolId&&
            j.Destination==a.DestinationSchoolId&&string.Equals(j.Year,a.SchoolYear,StringComparison.Ordinal);
        internal AdminImportDurableProgress ReadActivatedProgress(Guid? job,ImportLedgerAuthority a)
        {
            if(a?.IsValid!=true||job==Guid.Empty)return null;
            return Owned<AdminImportDurableProgress>((c,t)=>{
                if(!AdminImportGate.Readable(AdminImportGate.Inside(c,t))||!OwnerCurrent(c,t,a)||!DestinationCurrent(c,t,a))return null;
                if(!job.HasValue)
                {
                    using(var cmd=Cmd(c,t,@"SELECT TOP(1) JobId FROM dbo.AdminStudentImportJobs WHERE OwnerUserId=@owner
AND ((OwnerSchoolId IS NULL AND @school IS NULL) OR OwnerSchoolId=@school)
AND DestinationSchoolId=@dest AND ((SchoolYear IS NULL AND @year IS NULL) OR SchoolYear=@year)
ORDER BY IsTerminal,CreatedAtUtc DESC,JobId;",P("@owner",a.OwnerId),NullableInt("@school",a.OwnerSchoolId),
                        P("@dest",a.DestinationSchoolId),Year("@year",a.SchoolYear)))
                    {var id=cmd.ExecuteScalar();if(id==null)return null;job=(Guid)id;}
                }
                var j=ReadJob(c,t,job,a.OwnerId,null);
                if(!SameCurrentScope(j,a)||!Reconciled(c,t,j.Id))return null;
                bool exact=Matches(j,a);
                using(var cmd=Cmd(c,t,@"SELECT TotalRows,ProcessedRows,CreatedRows,ErrorRows,StoppedRows,IsTerminal,
CONVERT(bit,CASE WHEN IsTerminal=1 AND ReceiptExpiresAtUtc>SYSUTCDATETIME() AND PurgedAtUtc IS NULL AND CreatedRows+ErrorRows>0 THEN 1 ELSE 0 END),
CONVERT(bit,CASE WHEN IsTerminal=0 AND CancelRequestedAtUtc IS NULL AND DeadlineUtc>SYSUTCDATETIME() THEN 1 ELSE 0 END),
State,CONVERT(bit,CASE WHEN CancelRequestedAtUtc IS NOT NULL THEN 1 ELSE 0 END)
FROM dbo.AdminStudentImportJobs WHERE JobId=@id;",P("@id",j.Id)))
                using(var r=cmd.ExecuteReader())
                {
                    if(!r.Read())return null;
                    byte state=r.GetByte(8);
                    string status=state==0?"queued":state==1?"running":state==2?"completed":state==3?"cancelled":
                        state==5?"deadline": "held";
                    if(!r.GetBoolean(5)&&r.GetBoolean(9))status="cancelling";
                    return new AdminImportDurableProgress{Protocol=AdminImportGate.Protocol,Id=j.Id,Total=r.GetInt32(0),
                        Processed=r.GetInt32(1),Created=r.GetInt32(2),Errors=r.GetInt32(3),Stopped=r.GetInt32(4),IsTerminal=r.GetBoolean(5),
                        CanDownload=exact&&r.GetBoolean(6),CanCancel=exact&&r.GetBoolean(7),State=status};
                }
            },null);
        }
        private static string TextOrNull(SqlDataReader r,int i)=>r.IsDBNull(i)?null:r.GetString(i);
        private static int? IntOrNull(SqlDataReader r,int i)=>r.IsDBNull(i)?(int?)null:r.GetInt32(i);
        internal ImportDownloadSnapshot ReadActivatedDownload(Guid job,ImportLedgerAuthority a)
        {
            if(job==Guid.Empty||a?.IsValid!=true)return null;
            return Owned<ImportDownloadSnapshot>((c,t)=>{
                if(!AdminImportGate.Readable(AdminImportGate.Inside(c,t))||!OwnerCurrent(c,t,a)||!DestinationCurrent(c,t,a))return null;
                var j=ReadJob(c,t,job,a.OwnerId,null);
                if(!Matches(j,a)||!j.Terminal||!j.ReceiptUntil.HasValue||!Reconciled(c,t,job))return null;
                if((int)Scalar(c,t,@"SELECT COUNT(*) FROM dbo.AdminStudentImportJobs WHERE JobId=@id AND IsTerminal=1
AND PurgedAtUtc IS NULL AND ReceiptExpiresAtUtc>SYSUTCDATETIME();",P("@id",job))!=1)return null;
                var rows=new List<ImportDownloadRow>();
                using(var cmd=Cmd(c,t,@"SELECT r.RowOrdinal,r.Outcome,r.CreatedUserId,r.ResultCipher,
u.Id,u.IsActive,u.Role,u.SchoolId,u.ClassId,u.SubjectId,u.Username,u.FullName,u.SecurityStamp,u.ActivationCodeHash,
cl.IsActive,cl.SchoolId,cl.ClassName,cl.SchoolYear,s.IsActive,s.SubjectCode
FROM dbo.AdminStudentImportRows r
LEFT JOIN dbo.Users u WITH (HOLDLOCK) ON u.Id=r.CreatedUserId
LEFT JOIN dbo.Classes cl WITH (HOLDLOCK) ON cl.Id=u.ClassId
LEFT JOIN dbo.Subjects s WITH (HOLDLOCK) ON s.Id=u.SubjectId
WHERE r.JobId=@id ORDER BY r.RowOrdinal;",P("@id",job)))
                using(var r=cmd.ExecuteReader())while(r.Read())
                {
                    bool account=!r.IsDBNull(4);
                    rows.Add(new ImportDownloadRow{Ordinal=r.GetInt16(0),Outcome=r.GetByte(1),UserId=IntOrNull(r,2),
                        Cipher=r.IsDBNull(3)?null:(byte[])r[3],Active=account&&r.GetBoolean(5),Role=account?r.GetInt32(6):0,
                        School=IntOrNull(r,7),Class=IntOrNull(r,8),Subject=IntOrNull(r,9),Username=TextOrNull(r,10),Name=TextOrNull(r,11),
                        Stamp=TextOrNull(r,12),CodeHash=TextOrNull(r,13),ClassActive=!r.IsDBNull(14)&&r.GetBoolean(14),
                        ClassSchool=IntOrNull(r,15),ClassName=TextOrNull(r,16),ClassYear=TextOrNull(r,17),
                        SubjectActive=!r.IsDBNull(18)&&r.GetBoolean(18),SubjectCode=TextOrNull(r,19)});
                }
                if(rows.Count!=j.Total||rows.Any(x=>x.Outcome==0||x.Outcome!=3&&x.Cipher==null))return null;
                if((int)Scalar(c,t,@"SELECT COUNT(*) FROM dbo.AdminStudentImportJobs WHERE JobId=@id AND ReceiptExpiresAtUtc>SYSUTCDATETIME()
AND IsTerminal=1 AND PurgedAtUtc IS NULL;",P("@id",job))!=1)return null;
                return new ImportDownloadSnapshot{ReceiptUntil=j.ReceiptUntil.Value,Rows=rows.ToArray()};
            },null);
        }
    }
    internal sealed class AdminImportDurableService
    {
        private readonly ItExamDbContext _db;
        internal AdminImportDurableService(ItExamDbContext db){_db=db??throw new ArgumentNullException(nameof(db));}
        internal const string Unavailable="Không thể xác minh tác vụ nhập. Hãy kiểm tra tiến độ hoặc đăng nhập lại.";
        internal static ImportLedgerAuthority Authority(UserSessionModel owner,string session,int? requestedSchool,string year)
        {
            if(owner==null||!owner.IsAdmin||owner.UserId<=0||string.IsNullOrEmpty(session)||session.Length>128||
                string.IsNullOrEmpty(owner.SecurityStamp)||owner.SecurityStamp.Length>128||
                (owner.SchoolId.HasValue&&requestedSchool.HasValue&&owner.SchoolId!=requestedSchool))return null;
            int? destination=AdminUserImportService.ResolveSchoolId(owner,requestedSchool);
            if(!destination.HasValue)return null;
            var a=new ImportLedgerAuthority(owner.UserId,owner.SchoolId,destination.Value,year,DigestText(session),DigestText(owner.SecurityStamp));
            return a.IsValid?a:null;
        }
        private static byte[] DigestText(string text)
        {var bytes=Encoding.UTF8.GetBytes(text);try{return AdminStudentImportEnvelopeProtector.Digest(bytes);}finally{Array.Clear(bytes,0,bytes.Length);}}
        internal async Task<model_Result<AdminImportDurablePreview>> Preview(Stream file,string fileName,ImportLedgerAuthority a,CancellationToken stopping)
        {
            if(a?.IsValid!=true||AdminImportGate.ReadMode(_db)!=AdminImportMode.Enabled)return model_Result<AdminImportDurablePreview>.Fail(Unavailable);
            var result=await new AdminStudentImportWorkbookPreparation(_db).PreviewAsync(file,fileName,a,stopping);
            if(!result.IsSuccess)return model_Result<AdminImportDurablePreview>.Fail(result.Message);
            var data=result.Data;int errors=data.Rows.Count(x=>x.Status!="valid");
            // No account code exists in preview. Opaque ticket only, held in
            // browser memory; the server never accepts submitted row fields.
            return model_Result<AdminImportDurablePreview>.Success(new AdminImportDurablePreview{Protocol=AdminImportGate.Protocol,
                Ticket=Convert.ToBase64String(data.Ticket),TotalRows=data.Rows.Count,ValidRows=data.Rows.Count-errors,ErrorRows=errors,Rows=data.Rows},
                errors==0?"Tất cả các dòng hợp lệ.":errors+" dòng bị lỗi, "+(data.Rows.Count-errors)+" dòng hợp lệ.");
        }
        internal async Task<model_Result<Guid>> Start(Stream file,string fileName,string opaque,ImportLedgerAuthority a,CancellationToken stopping)
        {
            byte[] ticket=null,bytes=null;
            try
            {
                if(a?.IsValid!=true||!AdminImportGate.Readable(AdminImportGate.ReadMode(_db))||
                    string.IsNullOrEmpty(opaque)||opaque.Length>2732||file==null||
                    !string.Equals(Path.GetExtension(fileName),".xlsx",StringComparison.OrdinalIgnoreCase))
                    return model_Result<Guid>.Fail(Unavailable);
                ticket=Convert.FromBase64String(opaque);
                if(ticket.Length>2048||Convert.ToBase64String(ticket)!=opaque)return model_Result<Guid>.Fail(Unavailable);
                bytes=await AdminStudentImportWorkbookPreparation.ReadExactBoundedAsync(file,stopping);
                if(bytes==null||!ImportReplayTicket.TryRead(a,ticket,AdminStudentImportEnvelopeProtector.Digest(bytes),DateTime.UtcNow,out var replay))
                    return model_Result<Guid>.Fail("Tệp hoặc phiên xem trước đã thay đổi/hết hạn. Hãy xem trước lại.");
                var store=new AdminStudentImportLedgerStore(_db);
                var prior=store.FindActivatedReplay(replay);
                if(prior.Decision==ImportReplayDecision.Existing)return model_Result<Guid>.Success(prior.Id,"Đang có lượt nhập đã được tiếp nhận.");
                if(prior.Decision!=ImportReplayDecision.Missing||AdminImportGate.ReadMode(_db)!=AdminImportMode.Enabled)
                    return model_Result<Guid>.Fail(Unavailable);
                // New nonce requires exact current canonical reparse.
                model_Result<PreparedImportAdmission> prepared;
                using(var input=new MemoryStream(bytes,false))
                    prepared=await new AdminStudentImportWorkbookPreparation(_db).PrepareAsync(input,fileName,a,ticket,stopping);
                if(!prepared.IsSuccess)
                {
                    // A concurrent same-ticket admission may have committed
                    // usernames while the canonical reparse was in progress.
                    var concurrent=store.FindActivatedReplay(replay);
                    return concurrent.Decision==ImportReplayDecision.Existing
                        ?model_Result<Guid>.Success(concurrent.Id,"Đang có lượt nhập đã được tiếp nhận.")
                        :model_Result<Guid>.Fail(prepared.Message);
                }
                var admitted=store.AdmitActivated(prepared.Data);
                if(admitted.Decision==ImportLedgerDecision.Accepted||admitted.Decision==ImportLedgerDecision.Existing)
                    return model_Result<Guid>.Success(admitted.JobId,"Đang chờ xử lý tệp.");
                var reconciled=store.FindActivatedReplay(replay);
                if(reconciled.Decision==ImportReplayDecision.Existing)return model_Result<Guid>.Success(reconciled.Id,"Đang có lượt nhập đã được tiếp nhận.");
                return model_Result<Guid>.Fail("Chưa xác nhận được lượt nhập. Kiểm tra tiến độ trước khi thử lại.");
            }
            catch(OperationCanceledException)when(stopping.IsCancellationRequested){throw;}
            catch(Exception){return model_Result<Guid>.Fail(Unavailable);}
            finally{if(ticket!=null)Array.Clear(ticket,0,ticket.Length);if(bytes!=null)Array.Clear(bytes,0,bytes.Length);}
        }
        internal AdminImportDurableProgress Progress(Guid? id,ImportLedgerAuthority a)=>new AdminStudentImportLedgerStore(_db).ReadActivatedProgress(id,a);
        internal bool Cancel(Guid id,ImportLedgerAuthority a)=>AdminImportGate.Readable(AdminImportGate.ReadMode(_db))&&
            new AdminStudentImportLedgerStore(_db).RequestCancel(id,a);

        private static bool ScopeCurrent(ImportDownloadRow r,ImportLedgerAuthority a,AdminImportRowResult receipt,JObject identity)
        {
            if(!r.UserId.HasValue||!r.Active||r.School!=a.DestinationSchoolId||
                !ImportResultIdentity.Matches(identity,a.DestinationSchoolId,r.Class,r.Subject,r.Role,r.Stamp)||
                !string.Equals(r.Username,receipt.Username,StringComparison.Ordinal)||
                !string.Equals(r.Name,receipt.FullName,StringComparison.Ordinal))return false;
            if(r.Role==(int)UserRole.Student)
                return r.Class.HasValue&&!r.Subject.HasValue&&r.ClassActive&&r.ClassSchool==a.DestinationSchoolId&&
                    (a.SchoolYear==null||string.Equals(a.SchoolYear,r.ClassYear,StringComparison.Ordinal))&&receipt.Role=="Học sinh"&&
                    string.Equals(AdminUserImport.Key(r.ClassName),AdminUserImport.Key(receipt.ClassOrSubject),StringComparison.Ordinal);
            if(r.Role==(int)UserRole.Teacher)
                return r.Subject.HasValue&&!r.Class.HasValue&&r.SubjectActive&&receipt.Role=="Giáo viên"&&
                    string.Equals(AdminUserImport.Key(r.SubjectCode),AdminUserImport.Key(receipt.ClassOrSubject),StringComparison.Ordinal);
            return false;
        }
        private static bool EqualCipher(byte[] a,byte[] b)=>a==null?b==null:b!=null&&a.SequenceEqual(b);
        private static bool SameCodeAccount(ImportDownloadRow a,ImportDownloadRow b)=>
            a.UserId==b.UserId&&a.Active==b.Active&&a.Role==b.Role&&a.School==b.School&&a.Class==b.Class&&a.Subject==b.Subject&&
            a.Username==b.Username&&a.Name==b.Name&&a.Stamp==b.Stamp&&a.CodeHash==b.CodeHash&&a.ClassActive==b.ClassActive&&
            a.ClassSchool==b.ClassSchool&&a.ClassName==b.ClassName&&a.ClassYear==b.ClassYear&&a.SubjectActive==b.SubjectActive&&a.SubjectCode==b.SubjectCode;
        // Terminal exact current session/stamp only. Snapshot/decrypt/validate/
        // build outside SQL locks, final scope/hash/receipt reproof before issue.
        // Any unavailable key or expired/revoked receipt returns no XLSX.
        internal byte[] Download(Guid id,ImportLedgerAuthority a)
        {
            byte[] file=null,baseWorkbook=null;
            try
            {
                var store=new AdminStudentImportLedgerStore(_db);var first=store.ReadActivatedDownload(id,a);
                if(first==null)return null;
                var output=new List<AdminImportRowResult>();var codeOrdinals=new HashSet<int>();
                var statuses=new List<Tuple<int,int?,int?,string,string>>();
                foreach(var row in first.Rows)
                {
                    if(row.Outcome==3){statuses.Add(Tuple.Create(row.Ordinal,(int?)null,(int?)null,"Dừng","Chưa tạo tài khoản."));continue;}
                    if(row.Outcome!=1&&row.Outcome!=2)return null;
                    byte[] plain=null;
                    try
                    {
                        if(!AdminStudentImportEnvelopeProtector.TryUnprotect(a.Scope(id,row.Ordinal,ImportEnvelopeKind.Result),row.Cipher,out plain))return null;
                        var identity=JObject.Parse(Encoding.UTF8.GetString(plain));
                        var result=identity.ToObject<AdminImportRowResult>();
                        if(result==null||result.RowNumber<2||result.RowNumber>1048576)return null;
                        if(row.Outcome==2)
                        {
                            if(result.Status!="error"||result.ActivationCode!=null||row.UserId.HasValue)return null;
                            statuses.Add(Tuple.Create(row.Ordinal,(int?)result.RowNumber,(int?)null,"Lỗi",result.Message??""));continue;
                        }
                        if(result.Status!="created"||!row.UserId.HasValue||string.IsNullOrEmpty(result.ActivationCode))return null;
                        string normalized=AccountActivation.Normalize(result.ActivationCode);
                        bool current=ScopeCurrent(row,a,result,identity)&&normalized.Length==10&&row.CodeHash!=null&&
                            row.CodeHash.Length<=256&&row.CodeHash.StartsWith("1000.",StringComparison.Ordinal)&&PasswordHasherHelper.VerifyPassword(normalized,row.CodeHash);
                        if(current){codeOrdinals.Add(row.Ordinal);output.Add(result);}
                        else output.Add(new AdminImportRowResult()); // no stale/foreign names or codes
                        statuses.Add(Tuple.Create(row.Ordinal,(int?)result.RowNumber,(int?)(output.Count+1),current?"Đã tạo":"Mã không còn hợp lệ",
                            current?"":"Kiểm tra tài khoản; không tự cấp lại mã."));
                    }
                    finally{if(plain!=null)Array.Clear(plain,0,plain.Length);}
                }
                baseWorkbook=AdminUserImport.BuildActivationCodesWorkbook(output);
                using(var ms=new MemoryStream(baseWorkbook,false))using(var wb=new XLWorkbook(ms))
                {
                    var sheet=wb.Worksheets.Add("TrangThai");
                    string[] headers={"Thứ tự","Dòng Excel","Dòng mã","Trạng thái","Chi tiết"};
                    for(int i=0;i<headers.Length;i++)sheet.Cell(1,i+1).SetValue(headers[i]);
                    int r=2;
                    foreach(var status in statuses)
                    {
                        string[] values={status.Item1.ToString(),status.Item2?.ToString(),status.Item3?.ToString(),status.Item4,status.Item5};
                        for(int c=0;c<values.Length;c++){var cell=sheet.Cell(r,c+1);cell.Style.NumberFormat.Format="@";cell.SetValue(values[c]??"");cell.DataType=XLDataType.Text;}
                        r++;
                    }
                    using(var stream=new MemoryStream()){wb.SaveAs(stream);if(stream.Length>AdminStudentImportLedgerStore.MaxJobBytes)return null;file=stream.ToArray();}
                }
                var last=store.ReadActivatedDownload(id,a);
                if(last==null||last.ReceiptUntil!=first.ReceiptUntil||last.Rows.Length!=first.Rows.Length)return null;
                for(int i=0;i<first.Rows.Length;i++)
                {
                    var x=first.Rows[i];var y=last.Rows[i];
                    if(x.Ordinal!=y.Ordinal||x.Outcome!=y.Outcome||x.UserId!=y.UserId||!EqualCipher(x.Cipher,y.Cipher)||
                        codeOrdinals.Contains(x.Ordinal)&&!SameCodeAccount(x,y))return null;
                }
                var resultFile=file;file=null;return resultFile;
            }
            catch(Exception){return null;}
            finally{if(file!=null)Array.Clear(file,0,file.Length);if(baseWorkbook!=null)Array.Clear(baseWorkbook,0,baseWorkbook.Length);}
        }
    }
}
