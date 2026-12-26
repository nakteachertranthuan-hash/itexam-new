using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;

namespace itexam_v2.Services.Admin
{
    internal sealed class ImportWorkbookPreview
    {
        private readonly byte[] _ticket;
        internal byte[] Ticket => (byte[])_ticket.Clone();
        internal IReadOnlyList<AdminImportRowResult> Rows {get;private set;}
        internal int CompressedBytes {get;private set;}
        internal long ExpandedBytes {get;private set;}
        internal ImportWorkbookPreview(byte[] ticket,IReadOnlyList<AdminImportRowResult> rows,int compressed,long expanded)
        {_ticket=(byte[])ticket.Clone();Rows=rows;CompressedBytes=compressed;ExpandedBytes=expanded;}
    }

    // Dormant server-owned XLSX preparation. Existing legacy preview/execute
    // still use their original parser path. No controller or worker invokes this.
    internal sealed class AdminStudentImportWorkbookPreparation
    {
        private const int MaxZipEntries=4096;
        private readonly ItExamDbContext _db;
        internal AdminStudentImportWorkbookPreparation(ItExamDbContext db){_db=db??throw new ArgumentNullException(nameof(db));}
        private sealed class Parsed
        {
            internal ImportCanonicalRow[] Rows;
            internal AdminImportRowResult[] Results;
            internal byte[] WorkbookDigest;
            internal int Compressed;internal long Expanded;
        }
        private async Task<UserSessionModel> CurrentOwnerAsync(ImportLedgerAuthority a,CancellationToken stopping)
        {
            if(a?.IsValid!=true)return null;
            var owner=await _db.Users.AsNoTracking().Where(u=>u.Id==a.OwnerId)
                .Select(u=>new{u.Id,u.IsActive,u.Role,u.SchoolId,u.SecurityStamp,u.ActiveSessionStamp}).SingleOrDefaultAsync(stopping);
            if(owner==null||!owner.IsActive||owner.Role!=UserRole.Admin||owner.SchoolId!=a.OwnerSchoolId||
                string.IsNullOrEmpty(owner.SecurityStamp)||!string.Equals(owner.SecurityStamp,owner.ActiveSessionStamp,StringComparison.Ordinal))return null;
            var bytes=Encoding.UTF8.GetBytes(owner.SecurityStamp);
            try
            {
                if(!AdminStudentImportEnvelopeProtector.SameDigest(AdminStudentImportEnvelopeProtector.Digest(bytes),a.StampDigest))return null;
                return new UserSessionModel{UserId=owner.Id,Role=UserRole.Admin,SchoolId=owner.SchoolId};
            }
            finally{Array.Clear(bytes,0,bytes.Length);}
        }
        internal static async Task<byte[]> ReadExactBoundedAsync(Stream source,CancellationToken stopping)
        {
            if(source==null||!source.CanRead)return null;
            if(source.CanSeek)
            {
                if(source.Length>AdminUserImport.MaxFileBytes)return null;
                source.Position=0;
            }
            byte[] buffer=new byte[65536];
            try
            {
                using(var m=new MemoryStream())
                {
                    try
                    {
                    while(true)
                    {
                        stopping.ThrowIfCancellationRequested();
                        int limit=(int)Math.Min(buffer.Length,AdminUserImport.MaxFileBytes+1L-m.Length);
                        if(limit<=0)return null;
                        int n=await source.ReadAsync(buffer,0,limit,stopping);
                        if(n==0)break;
                        if(m.Length+n>AdminUserImport.MaxFileBytes)return null;
                        m.Write(buffer,0,n);
                    }
                    if(m.Length==0)return null;
                    var bytes=m.ToArray();
                    return bytes;
                    }
                    finally{if(m.TryGetBuffer(out var segment))Array.Clear(segment.Array,segment.Offset,segment.Count);}
                }
            }
            finally{Array.Clear(buffer,0,buffer.Length);}
        }
        private static bool ExpandedBound(byte[] bytes,CancellationToken stopping,out long expanded)
        {
            expanded=0;var buffer=new byte[65536];
            try
            {
                using(var source=new MemoryStream(bytes,false))
                using(var zip=new ZipArchive(source,ZipArchiveMode.Read))
                {
                    if(zip.Entries.Count<1||zip.Entries.Count>MaxZipEntries)return false;
                    foreach(var entry in zip.Entries)
                    {
                        stopping.ThrowIfCancellationRequested();
                        if(entry.Length<0||entry.Length>AdminUserImport.MaxUncompressedBytes-expanded)return false;
                        long actual=0;
                        using(var e=entry.Open())
                        {
                            while(true)
                            {
                                stopping.ThrowIfCancellationRequested();
                                int cap=(int)Math.Min(buffer.Length,AdminUserImport.MaxUncompressedBytes-expanded+1);
                                if(cap<=0)return false;
                                int n=e.Read(buffer,0,cap);
                                if(n==0)break;
                                actual+=n;expanded+=n;
                                if(expanded>AdminUserImport.MaxUncompressedBytes)return false;
                            }
                        }
                        if(actual!=entry.Length)return false;
                    }
                    return true;
                }
            }
            catch(OperationCanceledException)when(stopping.IsCancellationRequested){throw;}
            catch(Exception){return false;}
            finally{Array.Clear(buffer,0,buffer.Length);}
        }
        private async Task<model_Result<Parsed>> ParseExactAsync(Stream file,string fileName,ImportLedgerAuthority authority,CancellationToken stopping)
        {
            byte[] bytes=null;
            try
            {
                var owner=await CurrentOwnerAsync(authority,stopping);
                if(owner==null)return model_Result<Parsed>.Fail("Không thể xác minh phạm vi nhập tài khoản.");
                if(file==null||string.IsNullOrWhiteSpace(fileName))return model_Result<Parsed>.Fail("Vui lòng chọn tệp Excel (.xlsx).");
                if(!string.Equals(Path.GetExtension(fileName),".xlsx",StringComparison.OrdinalIgnoreCase))
                    return model_Result<Parsed>.Fail("Chỉ nhận tệp Excel .xlsx.");
                bytes=await ReadExactBoundedAsync(file,stopping);
                if(bytes==null)return model_Result<Parsed>.Fail("Tệp trống hoặc vượt quá 2 MB.");
                if(!ExpandedBound(bytes,stopping,out var expanded))
                    return model_Result<Parsed>.Fail("Tệp Excel không hợp lệ hoặc dữ liệu giải nén vượt giới hạn an toàn.");
                model_Result<AdminUserImportService.Prepared> prepared;
                using(var input=new MemoryStream(bytes,false))
                    prepared=await new AdminUserImportService(_db).PrepareDurableAsync(input,fileName,authority.DestinationSchoolId,
                        authority.SchoolYear,owner,stopping);
                if(!prepared.IsSuccess)return model_Result<Parsed>.Fail(prepared.Message);
                var p=prepared.Data;
                if(p==null||p.SchoolId!=authority.DestinationSchoolId||!string.Equals(p.SchoolYear,authority.SchoolYear,StringComparison.Ordinal)||
                    p.Rows==null||p.Rows.Count<1||p.Rows.Count>AdminUserImport.MaxRows)
                    return model_Result<Parsed>.Fail("Không thể xác minh phạm vi và số dòng nhập tài khoản.");
                if(await CurrentOwnerAsync(authority,stopping)==null)return model_Result<Parsed>.Fail("Không thể xác minh phạm vi nhập tài khoản.");
                var rows=new ImportCanonicalRow[p.Rows.Count];
                for(int i=0;i<p.Rows.Count;i++)
                {
                    stopping.ThrowIfCancellationRequested();
                    if(!ImportCanonicalRow.TryCreate(p.Rows[i],i+1,authority.DestinationSchoolId,authority.SchoolYear,out rows[i]))
                        return model_Result<Parsed>.Fail("Một hoặc nhiều dòng vượt giới hạn dữ liệu được bảo vệ; chưa tạo tác vụ.");
                }
                return model_Result<Parsed>.Success(new Parsed{Rows=rows,Results=p.Rows.Select(AdminUserImport.ToResult).ToArray(),
                    WorkbookDigest=AdminStudentImportEnvelopeProtector.Digest(bytes),Compressed=bytes.Length,Expanded=expanded},"OK");
            }
            catch(OperationCanceledException)when(stopping.IsCancellationRequested){throw;}
            catch(Exception){return model_Result<Parsed>.Fail("Không thể đọc tệp nhập tài khoản một cách an toàn.");}
            finally{if(bytes!=null)Array.Clear(bytes,0,bytes.Length);}
        }
        internal async Task<model_Result<ImportWorkbookPreview>> PreviewAsync(Stream file,string fileName,ImportLedgerAuthority a,CancellationToken stopping)
        {
            var parsed=await ParseExactAsync(file,fileName,a,stopping);
            if(!parsed.IsSuccess)return model_Result<ImportWorkbookPreview>.Fail(parsed.Message);
            var p=parsed.Data;
            if(!PreparedImportAdmission.TryIssue(a,p.WorkbookDigest,p.Rows,DateTime.UtcNow,out var ticket))
                return model_Result<ImportWorkbookPreview>.Fail("Không thể bảo vệ bản xem trước; chưa tạo tác vụ.");
            return model_Result<ImportWorkbookPreview>.Success(new ImportWorkbookPreview(ticket,Array.AsReadOnly(p.Results),p.Compressed,p.Expanded),"OK");
        }
        internal async Task<model_Result<PreparedImportAdmission>> PrepareAsync(Stream file,string fileName,ImportLedgerAuthority a,byte[] ticket,CancellationToken stopping)
        {
            var parsed=await ParseExactAsync(file,fileName,a,stopping);
            if(!parsed.IsSuccess)return model_Result<PreparedImportAdmission>.Fail(parsed.Message);
            var p=parsed.Data;
            if(!PreparedImportAdmission.TryPrepare(a,ticket,p.WorkbookDigest,p.Rows,DateTime.UtcNow,out var prepared))
                return model_Result<PreparedImportAdmission>.Fail("Tệp, dữ liệu kiểm tra hoặc phiên xem trước đã thay đổi/hết hạn. Hãy xem trước lại; chưa tạo tác vụ.");
            return model_Result<PreparedImportAdmission>.Success(prepared,"OK");
        }
    }
}
