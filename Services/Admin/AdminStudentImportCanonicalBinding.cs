using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using itexam_v2.Common.Enums;
using itexam_v2.Helpers.Security;
using itexam_v2.Models.Entities;
using Newtonsoft.Json;

namespace itexam_v2.Services.Admin
{
    // Dormant canonical codec for exact server-validated valid and error rows.
    // Error text/result semantics are retained inside protected envelopes only.
    internal sealed class ImportCanonicalRow
    {
        internal const int ParserVersion=2;
        private const int FieldLimit=4096, ErrorLimit=8192;
        private static readonly UTF8Encoding Utf8=new UTF8Encoding(false,true);
        internal int Ordinal {get;private set;}
        internal int DisplayRow {get;private set;}
        internal UserRole Role {get;private set;}
        internal bool IsError {get;private set;}
        internal int SchoolId {get;private set;}
        internal int? ClassId {get;private set;}
        internal int? SubjectId {get;private set;}
        internal string Year {get;private set;}
        internal string RoleText {get;private set;}
        internal string Username {get;private set;}
        internal string FullName {get;private set;}
        internal string ClassName {get;private set;}
        internal string SubjectCode {get;private set;}
        internal string ErrorMessage {get;private set;}
        internal string ClassOrSubject=>Role==UserRole.Teacher?SubjectCode:ClassName;
        private ImportCanonicalRow(){}
        private static bool Bounded(string value,int max)=>(value?.Length??0)<=max;
        private bool Valid()
        {
            if(Ordinal<1||Ordinal>1000||DisplayRow<2||DisplayRow>1048576||SchoolId<=0||
                (Year!=null&&!Regex.IsMatch(Year,@"\A[0-9]{4}-[0-9]{4}\z"))||
                !Bounded(RoleText,FieldLimit)||!Bounded(Username,FieldLimit)||!Bounded(FullName,FieldLimit)||
                !Bounded(ClassName,FieldLimit)||!Bounded(SubjectCode,FieldLimit)||!Bounded(ErrorMessage,ErrorLimit)||
                (ClassId.HasValue&&ClassId<=0)||(SubjectId.HasValue&&SubjectId<=0)||
                (Role==UserRole.Student&&SubjectId.HasValue)||(Role==UserRole.Teacher&&ClassId.HasValue)||
                (Role!=(UserRole)0&&Role!=UserRole.Student&&Role!=UserRole.Teacher)||
                (Role==(UserRole)0&&(ClassId.HasValue||SubjectId.HasValue)))return false;
            if(IsError)return !string.IsNullOrEmpty(ErrorMessage); // exact existing localized validation result
            return ErrorMessage==null&&!string.IsNullOrEmpty(Username)&&Regex.IsMatch(Username,@"\A[A-Za-z0-9_.\-]{3,100}\z")&&
                !string.IsNullOrEmpty(FullName)&&FullName.Length<=150&&FullName==Regex.Replace(FullName.Trim(),@"\s+"," ")&&
                !string.IsNullOrEmpty(ClassOrSubject)&&ClassOrSubject==ClassOrSubject.Trim()&&
                ((Role==UserRole.Student&&ClassId>0&&!SubjectId.HasValue)||(Role==UserRole.Teacher&&SubjectId>0&&!ClassId.HasValue));
        }
        internal bool Matches(ImportLedgerAuthority a,int ordinal) => a?.IsValid==true&&Ordinal==ordinal&&SchoolId==a.DestinationSchoolId&&
            string.Equals(Year,a.SchoolYear,StringComparison.Ordinal);
        internal static bool TryCreate(AdminImportRow row,int ordinal,int school,string year,out ImportCanonicalRow canonical)
        {
            canonical=null;
            if(row==null)return false;
            var c=new ImportCanonicalRow{Ordinal=ordinal,DisplayRow=row.RowNumber,Role=row.Role??(UserRole)0,IsError=!row.IsValid,
                SchoolId=school,ClassId=row.ClassId,SubjectId=row.SubjectId,Year=year,RoleText=row.RoleText,Username=row.Username,FullName=row.FullName,
                ClassName=row.ClassName,SubjectCode=row.SubjectCode,ErrorMessage=row.IsValid?null:AdminUserImport.ToResult(row).Message};
            if(!c.Valid())return false;
            try{var encoded=c.Encode();bool fits=encoded.Length<=AdminStudentImportEnvelopeProtector.MaxPlainBytes-512;Array.Clear(encoded,0,encoded.Length);if(!fits)return false;canonical=c;return true;}
            catch(Exception){return false;} // explicit entire-preview HOLD if exact row will not fit; never truncate
        }
        internal AdminImportRowResult Receipt(string activationCode)
        {
            if(IsError&&activationCode!=null)throw new InvalidOperationException();
            return new AdminImportRowResult{RowNumber=DisplayRow,
                Role=Role==UserRole.Teacher?"Giáo viên":Role==UserRole.Student?"Học sinh":RoleText,
                Username=Username,FullName=FullName,ClassOrSubject=ClassOrSubject,
                Status=IsError?"error":"created",Message=IsError?ErrorMessage:"Đã tạo tài khoản.",ActivationCode=activationCode};
        }
        private static void WriteText(BinaryWriter w,string value)
        {
            if(value==null){w.Write(-1);return;}
            var bytes=Utf8.GetBytes(value);w.Write(bytes.Length);w.Write(bytes);Array.Clear(bytes,0,bytes.Length);
        }
        private static string ReadText(BinaryReader r,int max)
        {
            int len=r.ReadInt32();
            if(len==-1)return null;
            if(len<0||len>max*4||len>r.BaseStream.Length-r.BaseStream.Position)throw new FormatException();
            byte[] b=r.ReadBytes(len);
            try{string value=Utf8.GetString(b);if(value.Length>max)throw new FormatException();return value;}
            finally{Array.Clear(b,0,b.Length);}
        }
        internal byte[] Encode()
        {
            if(!Valid())throw new InvalidOperationException("Invalid canonical import row.");
            using(var m=new MemoryStream())
            using(var w=new BinaryWriter(m,Utf8,true))
            {
                w.Write(ParserVersion);w.Write(Ordinal);w.Write(DisplayRow);w.Write((int)Role);w.Write(IsError);w.Write(SchoolId);
                w.Write(ClassId??0);w.Write(SubjectId??0);WriteText(w,Year);WriteText(w,RoleText);WriteText(w,Username);WriteText(w,FullName);
                WriteText(w,ClassName);WriteText(w,SubjectCode);WriteText(w,ErrorMessage);
                w.Flush();var bytes=m.ToArray();
                if(m.TryGetBuffer(out var buffer))Array.Clear(buffer.Array,buffer.Offset,buffer.Count);
                if(bytes.Length>AdminStudentImportEnvelopeProtector.MaxPlainBytes){Array.Clear(bytes,0,bytes.Length);throw new InvalidOperationException();}
                return bytes;
            }
        }
        internal static bool TryDecode(byte[] bytes,out ImportCanonicalRow row)
        {
            row=null;
            if(bytes==null||bytes.Length<1||bytes.Length>AdminStudentImportEnvelopeProtector.MaxPlainBytes)return false;
            try
            {
                using(var m=new MemoryStream(bytes,false))using(var r=new BinaryReader(m,Utf8,true))
                {
                    if(r.ReadInt32()!=ParserVersion)return false;
                    var c=new ImportCanonicalRow{Ordinal=r.ReadInt32(),DisplayRow=r.ReadInt32(),Role=(UserRole)r.ReadInt32(),
                        IsError=r.ReadBoolean(),SchoolId=r.ReadInt32()};
                    int cls=r.ReadInt32(),subject=r.ReadInt32();
                    c.ClassId=cls==0?(int?)null:cls;c.SubjectId=subject==0?(int?)null:subject;
                    c.Year=ReadText(r,20);c.RoleText=ReadText(r,FieldLimit);c.Username=ReadText(r,FieldLimit);c.FullName=ReadText(r,FieldLimit);
                    c.ClassName=ReadText(r,FieldLimit);c.SubjectCode=ReadText(r,FieldLimit);c.ErrorMessage=ReadText(r,ErrorLimit);
                    if(m.Position!=m.Length||!c.Valid())return false;
                    var encoded=c.Encode();
                    try{if(!encoded.SequenceEqual(bytes))return false;}
                    finally{Array.Clear(encoded,0,encoded.Length);}
                    row=c;return true;
                }
            }
            catch(Exception){return false;}
        }
    }

    // Versioned pending payload, authenticated by the existing per-job/row purpose.
    // One legacy default password hash per job is repeated only inside valid
    // encrypted pending envelopes so restart preserves the exact job hash.
    // Error rows contain no password hash; no raw hash metadata or new KDF format.
    internal static class ImportPendingFrame
    {
        private const int Version=1;
        private static readonly UTF8Encoding Utf8=new UTF8Encoding(false,true);
        private static bool HashShape(string hash)
        {
            if(string.IsNullOrEmpty(hash)||hash.Length>500)return false;
            var p=hash.Split('.');
            if(p.Length!=3||p[0]!="10000")return false;
            try
            {
                var salt=Convert.FromBase64String(p[1]);var key=Convert.FromBase64String(p[2]);
                try{return salt.Length==16&&key.Length==32&&Convert.ToBase64String(salt)==p[1]&&Convert.ToBase64String(key)==p[2];}
                finally{Array.Clear(salt,0,salt.Length);Array.Clear(key,0,key.Length);}
            }
            catch(FormatException){return false;}
        }
        internal static byte[] Encode(ImportCanonicalRow row,string defaultHash)
        {
            if(row==null||(row.IsError?defaultHash!=null:!HashShape(defaultHash)))throw new InvalidOperationException();
            byte[] canonical=row.Encode(),hash=defaultHash==null?null:Utf8.GetBytes(defaultHash);
            try
            {
                using(var m=new MemoryStream())using(var w=new BinaryWriter(m,Utf8,true))
                {
                    w.Write(Version);w.Write(canonical.Length);w.Write(canonical);w.Write(hash==null?-1:hash.Length);
                    if(hash!=null)w.Write(hash);
                    w.Flush();var bytes=m.ToArray();if(m.TryGetBuffer(out var buffer))Array.Clear(buffer.Array,buffer.Offset,buffer.Count);
                    if(bytes.Length>AdminStudentImportEnvelopeProtector.MaxPlainBytes){Array.Clear(bytes,0,bytes.Length);throw new InvalidOperationException();}
                    return bytes;
                }
            }
            finally{Array.Clear(canonical,0,canonical.Length);if(hash!=null)Array.Clear(hash,0,hash.Length);}
        }
        internal static bool TryDecode(byte[] bytes,out ImportCanonicalRow row,out string defaultHash)
        {
            row=null;defaultHash=null;
            if(bytes==null||bytes.Length<1||bytes.Length>AdminStudentImportEnvelopeProtector.MaxPlainBytes)return false;
            byte[] canonical=null,hash=null;
            try
            {
                using(var m=new MemoryStream(bytes,false))using(var r=new BinaryReader(m,Utf8,true))
                {
                    if(r.ReadInt32()!=Version)return false;
                    int n=r.ReadInt32();if(n<1||n>bytes.Length-12)return false;
                    canonical=r.ReadBytes(n);if(canonical.Length!=n||!ImportCanonicalRow.TryDecode(canonical,out var decoded))return false;
                    int len=r.ReadInt32();string text=null;
                    if(len!=-1)
                    {
                        if(len<1||len>500||len>m.Length-m.Position)return false;
                        hash=r.ReadBytes(len);text=Utf8.GetString(hash);
                    }
                    if(m.Position!=m.Length||(decoded.IsError?text!=null:!HashShape(text)))return false;
                    row=decoded;defaultHash=text;return true;
                }
            }
            catch(Exception){return false;}
            finally{if(canonical!=null)Array.Clear(canonical,0,canonical.Length);if(hash!=null)Array.Clear(hash,0,hash.Length);}
        }
    }

    // Additive private metadata inside the authenticated result cipher only.
    // Older receipts still decode as AdminImportRowResult, but without this
    // exact identity cannot release an activation code through the new route.
    internal static class ImportResultIdentity
    {
        internal static byte[] Encode(AdminImportRowResult result,int school,int? cls,int? subject,UserRole role,string stamp)
        {
            var obj=Newtonsoft.Json.Linq.JObject.FromObject(result);
            obj["ImportIdentityVersion"]=2;obj["ImportSchoolId"]=school;obj["ImportClassId"]=cls.HasValue?new Newtonsoft.Json.Linq.JValue(cls.Value):Newtonsoft.Json.Linq.JValue.CreateNull();
            obj["ImportSubjectId"]=subject.HasValue?new Newtonsoft.Json.Linq.JValue(subject.Value):Newtonsoft.Json.Linq.JValue.CreateNull();
            obj["ImportRole"]=(int)role;obj["ImportSecurityStamp"]=stamp;
            return Encoding.UTF8.GetBytes(obj.ToString(Newtonsoft.Json.Formatting.None));
        }
        internal static bool Matches(Newtonsoft.Json.Linq.JObject obj,int school,int? cls,int? subject,int role,string stamp)
        {
            try
            {
                return (int?)obj["ImportIdentityVersion"]==2&&(int?)obj["ImportSchoolId"]==school&&
                    obj.Property("ImportClassId")!=null&&(int?)obj["ImportClassId"]==cls&&
                    obj.Property("ImportSubjectId")!=null&&(int?)obj["ImportSubjectId"]==subject&&
                    (int?)obj["ImportRole"]==role&&!string.IsNullOrEmpty(stamp)&&
                    string.Equals((string)obj["ImportSecurityStamp"],stamp,StringComparison.Ordinal);
            }
            catch(Exception){return false;}
        }
    }

    internal sealed class ImportReplayTicket
    {
        internal Guid Nonce{get;private set;}
        internal ImportLedgerAuthority Authority{get;private set;}
        internal int Count{get;private set;}
        internal DateTime IssuedUtc{get;private set;}
        internal DateTime ExpiresUtc{get;private set;}
        private byte[] _workbook;
        internal byte[] WorkbookDigest=>(byte[])_workbook.Clone();
        private ImportReplayTicket(){}
        // This reduced check is ONLY for reading an existing authoritative
        // nonce. A new admission still requires the full canonical row digest.
        internal static bool TryRead(ImportLedgerAuthority a,byte[] ticket,byte[] exactWorkbook,DateTime now,out ImportReplayTicket replay)
        {
            replay=null;byte[] plain=null;
            if(a?.IsValid!=true||exactWorkbook?.Length!=32||now.Kind!=DateTimeKind.Utc)return false;
            try
            {
                if(!AdminStudentImportEnvelopeProtector.TryUnprotectPreview(a,ticket,out plain))return false;
                using(var m=new MemoryStream(plain,false))using(var r=new BinaryReader(m,Encoding.UTF8,true))
                {
                    if(r.ReadInt32()!=1||r.ReadInt32()!=ImportCanonicalRow.ParserVersion)return false;
                    Guid nonce=new Guid(r.ReadBytes(16));
                    var issued=new DateTime(r.ReadInt64(),DateTimeKind.Utc);var expires=new DateTime(r.ReadInt64(),DateTimeKind.Utc);
                    int count=r.ReadInt32();byte[] workbook=r.ReadBytes(32),canonical=r.ReadBytes(32);
                    if(nonce==Guid.Empty||expires!=issued.AddMinutes(15)||now<issued||now>=expires||count<1||count>1000||
                        !AdminStudentImportEnvelopeProtector.SameDigest(workbook,exactWorkbook)||canonical.Length!=32||m.Position!=m.Length)return false;
                    replay=new ImportReplayTicket{Nonce=nonce,Authority=a,Count=count,_workbook=(byte[])workbook.Clone(),IssuedUtc=issued,ExpiresUtc=expires};
                    return true;
                }
            }
            catch(Exception){return false;}
            finally{if(plain!=null)Array.Clear(plain,0,plain.Length);}
        }
    }

    internal sealed class PreparedImportAdmission
    {
        internal Guid JobId{get;private set;}
        internal Guid Nonce{get;private set;}
        internal ImportLedgerAuthority Authority{get;private set;}
        private byte[] _workbook;
        internal byte[] WorkbookDigest=>(byte[])_workbook.Clone();
        internal DateTime IssuedUtc{get;private set;}
        internal DateTime ExpiresUtc{get;private set;}
        internal IReadOnlyList<ImportLedgerInput> Rows{get;private set;}
        internal long ReservedBytes {get;private set;}
        private PreparedImportAdmission(){}
        private static bool TryRows(ImportLedgerAuthority a,IReadOnlyList<ImportCanonicalRow> rows,out byte[] digest)
        {
            digest=null;if(a?.IsValid!=true||rows==null||rows.Count<1||rows.Count>1000)return false;
            try
            {
                using(var sha=SHA256.Create())
                {
                    byte[] header=BitConverter.GetBytes(ImportCanonicalRow.ParserVersion);
                    sha.TransformBlock(header,0,header.Length,header,0);
                    int last=1;
                    for(int i=0;i<rows.Count;i++)
                    {
                        var row=rows[i];
                        if(row==null||!row.Matches(a,i+1)||row.DisplayRow<=last)return false;
                        last=row.DisplayRow;var bytes=row.Encode();
                        try
                        {
                            var size=BitConverter.GetBytes(bytes.Length);sha.TransformBlock(size,0,size.Length,size,0);
                            sha.TransformBlock(bytes,0,bytes.Length,bytes,0);
                        }
                        finally{Array.Clear(bytes,0,bytes.Length);}
                    }
                    sha.TransformFinalBlock(new byte[0],0,0);digest=sha.Hash;return true;
                }
            }
            catch(Exception){return false;}
        }
        internal static bool TryIssue(ImportLedgerAuthority a,byte[] workbookDigest,IReadOnlyList<ImportCanonicalRow> rows,
            DateTime utcNow,out byte[] ticket)
        {
            ticket=null;
            rows=rows?.ToArray(); workbookDigest=workbookDigest==null?null:(byte[])workbookDigest.Clone();
            if(utcNow.Kind!=DateTimeKind.Utc||workbookDigest?.Length!=32||!TryRows(a,rows,out var canonical))return false;
            byte[] payload=null;
            try
            {
                using(var m=new MemoryStream())using(var w=new BinaryWriter(m,Encoding.UTF8,true))
                {
                    w.Write(1);w.Write(ImportCanonicalRow.ParserVersion);w.Write(Guid.NewGuid().ToByteArray());
                    w.Write(utcNow.Ticks);w.Write(utcNow.AddMinutes(15).Ticks);w.Write(rows.Count);
                    w.Write(workbookDigest);w.Write(canonical);w.Flush();payload=m.ToArray();
                    if(m.TryGetBuffer(out var buffer))Array.Clear(buffer.Array,buffer.Offset,buffer.Count);
                }
                return AdminStudentImportEnvelopeProtector.TryProtectPreview(a,payload,out ticket);
            }
            catch(Exception){return false;}
            finally{if(payload!=null)Array.Clear(payload,0,payload.Length);Array.Clear(canonical,0,canonical.Length);}
        }
        internal static bool TryPrepare(ImportLedgerAuthority a,byte[] ticket,byte[] workbookDigest,IReadOnlyList<ImportCanonicalRow> rows,
            DateTime utcNow,out PreparedImportAdmission prepared)
        {
            prepared=null;
            rows=rows?.ToArray(); workbookDigest=workbookDigest==null?null:(byte[])workbookDigest.Clone();
            if(utcNow.Kind!=DateTimeKind.Utc||workbookDigest?.Length!=32||!TryRows(a,rows,out var canonical))return false;
            byte[] payload=null;
            try
            {
                if(!AdminStudentImportEnvelopeProtector.TryUnprotectPreview(a,ticket,out payload))return false;
                Guid nonce;DateTime issued,expires;
                using(var m=new MemoryStream(payload,false))using(var r=new BinaryReader(m,Encoding.UTF8,true))
                {
                    if(r.ReadInt32()!=1||r.ReadInt32()!=ImportCanonicalRow.ParserVersion)return false;
                    nonce=new Guid(r.ReadBytes(16));issued=new DateTime(r.ReadInt64(),DateTimeKind.Utc);expires=new DateTime(r.ReadInt64(),DateTimeKind.Utc);
                    if(nonce==Guid.Empty||expires!=issued.AddMinutes(15)||utcNow<issued||utcNow>=expires||r.ReadInt32()!=rows.Count||
                        !AdminStudentImportEnvelopeProtector.SameDigest(r.ReadBytes(32),workbookDigest)||
                        !AdminStudentImportEnvelopeProtector.SameDigest(r.ReadBytes(32),canonical)||m.Position!=m.Length)return false;
                }
                var job=Guid.NewGuid();var protectedRows=new List<ImportLedgerInput>(rows.Count);long reserved=0;
                string defaultHash=rows.Any(r=>!r.IsError)?PasswordHasherHelper.HashPassword(AdminUserImport.DefaultPassword):null;
                foreach(var row in rows)
                {
                    var bytes=ImportPendingFrame.Encode(row,row.IsError?null:defaultHash);
                    try
                    {
                        if(!AdminStudentImportEnvelopeProtector.TryProtect(a.Scope(job,row.Ordinal,ImportEnvelopeKind.Input),bytes,out var cipher))return false;
                        // Estimate the actual protected result shape with a same-length
                        // ASCII placeholder only; invalid rows use their exact error text.
                        byte[] estimate=row.IsError?Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(row.Receipt(null))):
                            ImportResultIdentity.Encode(row.Receipt("AAAAA-AAAAA"),row.SchoolId,row.ClassId,row.SubjectId,row.Role,new string('0',32));
                        int resultReservation;
                        try
                        {
                            if(!AdminStudentImportEnvelopeProtector.TryProtect(a.Scope(job,row.Ordinal,ImportEnvelopeKind.Result),estimate,out var estimatedCipher))return false;
                            resultReservation=Math.Min(AdminStudentImportEnvelopeProtector.MaxCipherBytes,Math.Max(512,estimatedCipher.Length+256));
                        }
                        finally{Array.Clear(estimate,0,estimate.Length);}
                        reserved+=cipher.Length+(long)resultReservation;
                        if(reserved>AdminStudentImportLedgerStore.MaxJobBytes)return false;
                        protectedRows.Add(new ImportLedgerInput(row.Ordinal,cipher,resultReservation));
                    }
                    finally{Array.Clear(bytes,0,bytes.Length);}
                }
                prepared=new PreparedImportAdmission{JobId=job,Nonce=nonce,Authority=a,_workbook=(byte[])workbookDigest.Clone(),
                    IssuedUtc=issued,ExpiresUtc=expires,Rows=protectedRows.AsReadOnly(),ReservedBytes=reserved};
                return true;
            }
            catch(Exception){return false;}
            finally{if(payload!=null)Array.Clear(payload,0,payload.Length);Array.Clear(canonical,0,canonical.Length);}
        }
    }

    internal sealed class PendingImportRow
    {
        internal Guid JobId{get;private set;}
        internal Guid Lease{get;private set;}
        internal ImportLedgerAuthority Authority{get;private set;}
        internal int Ordinal{get;private set;}
        private readonly byte[] _cipher,_digest;
        internal byte[] Cipher=>_cipher==null?null:(byte[])_cipher.Clone();
        internal byte[] Digest=>_digest==null?null:(byte[])_digest.Clone();
        internal PendingImportRow(Guid job,Guid lease,ImportLedgerAuthority a,int ordinal,byte[] cipher,byte[] digest)
        {JobId=job;Lease=lease;Authority=a;Ordinal=ordinal;_cipher=cipher==null?null:(byte[])cipher.Clone();_digest=digest==null?null:(byte[])digest.Clone();}
    }

    internal sealed class PreparedImportRow
    {
        internal Guid JobId{get;private set;}
        internal Guid Lease{get;private set;}
        internal ImportLedgerAuthority Authority{get;private set;}
        internal int Ordinal{get;private set;}
        private byte[] _digest,_receipt;
        private AppUser _account;
        internal byte[] InputDigest=>(byte[])_digest.Clone();
        internal byte[] ReceiptCipher=>(byte[])_receipt.Clone();
        // Caller receives only an independent copy; changing it cannot change commit.
        internal AppUser Account=>new AppUser{Username=_account.Username,PasswordHash=_account.PasswordHash,FullName=_account.FullName,
            Email=_account.Email,Role=_account.Role,SchoolId=_account.SchoolId,ClassId=_account.ClassId,SubjectId=_account.SubjectId,
            SecurityStamp=_account.SecurityStamp,IsActive=_account.IsActive,CreatedAt=_account.CreatedAt,
            GoogleLinkPromptHandled=_account.GoogleLinkPromptHandled,ActivationCodeHash=_account.ActivationCodeHash};
        private PreparedImportRow(){}
        // Only generates another server-owned email, never accepts caller fields.
        // The original immutable code/hash/receipt remains the same.
        internal PreparedImportRow RegenerateEmail()
        {
            var account=Account;account.Email=AdminUserImport.GenerateEmail(account.Role);
            return new PreparedImportRow{JobId=JobId,Lease=Lease,Authority=Authority,Ordinal=Ordinal,
                _digest=InputDigest,_receipt=ReceiptCipher,_account=account};
        }
        internal static bool TryCreate(PendingImportRow pending,out PreparedImportRow prepared)
        {
            prepared=null;
            if(pending==null||pending.JobId==Guid.Empty||pending.Lease==Guid.Empty||pending.Authority?.IsValid!=true||
                !AdminStudentImportEnvelopeProtector.SameDigest(AdminStudentImportEnvelopeProtector.Digest(pending.Cipher),pending.Digest))return false;
            byte[] plaintext=null,receipt=null;
            try
            {
                var a=pending.Authority;
                if(!AdminStudentImportEnvelopeProtector.TryUnprotect(a.Scope(pending.JobId,pending.Ordinal,ImportEnvelopeKind.Input),pending.Cipher,out plaintext)||
                    !ImportPendingFrame.TryDecode(plaintext,out var row,out var defaultHash)||!row.Matches(a,pending.Ordinal)||row.IsError)return false;
                // Exact existing account semantics: authenticated one per-job default
                // hash, new activation code only for this pending preparation.
                string code=AccountActivation.GenerateCode();
                var account=new AppUser{Username=row.Username,FullName=row.FullName,Role=row.Role,SchoolId=row.SchoolId,
                    ClassId=row.ClassId,SubjectId=row.SubjectId,Email=AdminUserImport.GenerateEmail(row.Role),
                    PasswordHash=defaultHash,ActivationCodeHash=AccountActivation.HashCode(code)};
                var result=row.Receipt(code);
                receipt=ImportResultIdentity.Encode(result,row.SchoolId,row.ClassId,row.SubjectId,row.Role,account.SecurityStamp);
                if(!AdminStudentImportEnvelopeProtector.TryProtect(a.Scope(pending.JobId,pending.Ordinal,ImportEnvelopeKind.Result),receipt,out var cipher))return false;
                prepared=new PreparedImportRow{JobId=pending.JobId,Lease=pending.Lease,Authority=a,Ordinal=pending.Ordinal,
                    _digest=pending.Digest,_receipt=cipher,_account=account};
                return true;
            }
            catch(Exception){return false;}
            finally{if(plaintext!=null)Array.Clear(plaintext,0,plaintext.Length);if(receipt!=null)Array.Clear(receipt,0,receipt.Length);}
        }
    }
    // Exact sealed error receipt, with no account fields. The batch ledger
    // commits outcome2 atomically; valid-row fallback requires store proof.
    internal sealed class PreparedImportErrorRow
    {
        internal Guid JobId{get;private set;}
        internal Guid Lease{get;private set;}
        internal ImportLedgerAuthority Authority{get;private set;}
        internal int Ordinal{get;private set;}
        private byte[] _digest,_receipt;
        internal byte[] InputDigest=>(byte[])_digest.Clone();
        internal byte[] ReceiptCipher=>(byte[])_receipt.Clone();
        private PreparedImportErrorRow(){}
        internal static bool TryCreate(PendingImportRow pending,out PreparedImportErrorRow prepared) => Create(pending,null,out prepared);
        internal static bool TryCreateKnownFailure(PendingImportRow pending,AdminStudentImportLedgerStore.KnownFailureProof proof,out PreparedImportErrorRow prepared)
        {
            prepared=null;
            return proof!=null&&proof.Matches(pending)&&Create(pending,proof,out prepared);
        }
        private static bool Create(PendingImportRow pending,AdminStudentImportLedgerStore.KnownFailureProof proof,out PreparedImportErrorRow prepared)
        {
            prepared=null;
            if(pending==null||pending.JobId==Guid.Empty||pending.Lease==Guid.Empty||pending.Authority?.IsValid!=true||
                !AdminStudentImportEnvelopeProtector.SameDigest(AdminStudentImportEnvelopeProtector.Digest(pending.Cipher),pending.Digest))return false;
            byte[] plaintext=null,resultBytes=null;
            try
            {
                var a=pending.Authority;
                if(!AdminStudentImportEnvelopeProtector.TryUnprotect(a.Scope(pending.JobId,pending.Ordinal,ImportEnvelopeKind.Input),pending.Cipher,out plaintext)||
                    !ImportPendingFrame.TryDecode(plaintext,out var row,out _)||!row.Matches(a,pending.Ordinal))return false;
                AdminImportRowResult result;
                if(proof==null){if(!row.IsError)return false;result=row.Receipt(null);}
                else
                {
                    if(row.IsError)return false;result=row.Receipt(null);result.Status="error";
                    switch(proof.Reason)
                    {
                        case AdminStudentImportLedgerStore.KnownFailure.UsernameExists: result.Message="Tên đăng nhập \""+row.Username+"\" đã tồn tại.";break;
                        case AdminStudentImportLedgerStore.KnownFailure.EmailUnavailable: result.Message="Không tạo được email riêng cho tài khoản, vui lòng thử lại.";break;
                        case AdminStudentImportLedgerStore.KnownFailure.Constraint: result.Message="Dữ liệu không còn thỏa ràng buộc (trường, lớp hoặc môn học có thể đã thay đổi; SQL 547).";break;
                        default:return false;
                    }
                }
                resultBytes=Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(result));
                if(!AdminStudentImportEnvelopeProtector.TryProtect(a.Scope(pending.JobId,pending.Ordinal,ImportEnvelopeKind.Result),resultBytes,out var cipher))return false;
                prepared=new PreparedImportErrorRow{JobId=pending.JobId,Lease=pending.Lease,Authority=a,Ordinal=pending.Ordinal,
                    _digest=pending.Digest,_receipt=cipher};return true;
            }
            catch(Exception){return false;}
            finally{if(plaintext!=null)Array.Clear(plaintext,0,plaintext.Length);if(resultBytes!=null)Array.Clear(resultBytes,0,resultBytes.Length);}
        }
    }

}
