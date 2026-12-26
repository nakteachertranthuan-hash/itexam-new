using System;
using System.Configuration;
using System.Data.Entity;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Security;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Services.Auth;

namespace itexam_v2.Services.Practices
{
    internal enum GradeSchemaMode { Unknown, Preactivation, Dormant, Active }
    internal enum GradeAdmissionMode { Unavailable, Legacy, Paused, Enabled }

    // No flag or schema-only bypass. Active schema is a future reviewed DDL
    // contract; never return to legacy writes simply because admissions are off.
    internal static class PracticeGradeActivation
    {
        internal const string Setting = "PracticeGrade:EnableIntents";
        internal static GradeAdmissionMode Decide(GradeSchemaMode schema, string setting)
        {
            bool enabled=false;
            if (setting!=null && !bool.TryParse(setting,out enabled)) return GradeAdmissionMode.Unavailable;
            if (schema==GradeSchemaMode.Active) return enabled?GradeAdmissionMode.Enabled:GradeAdmissionMode.Paused;
            if (!enabled&&(schema==GradeSchemaMode.Preactivation||schema==GradeSchemaMode.Dormant)) return GradeAdmissionMode.Legacy;
            return GradeAdmissionMode.Unavailable;
        }

        // Future activation DDL must deliberately create the database-level
        // version marker and trusted OperationV1 constraint; schema50 has neither.
        // Metadata visibility/read failure is unavailable, not legacy.
        internal static async Task<GradeSchemaMode> ReadSchemaAsync(ItExamDbContext db,CancellationToken stopping=default)
        {
            try
            {
                int value=await db.Database.SqlQuery<int>(@"
;WITH Checked AS (
 SELECT parent_object_id,name,is_disabled,is_not_trusted,
 LOWER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(definition,N'[',N''),N']',N''),N'(',N''),N')',N''),N' ',N''),CHAR(13),N''),CHAR(10),N'')) AS Expr
 FROM sys.check_constraints
)
SELECT CASE
 WHEN OBJECT_ID(N'dbo.PracticeClosureIntents',N'U') IS NULL OR OBJECT_ID(N'dbo.StudentPractices',N'U') IS NULL
   OR NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID(N'dbo.PracticeClosureIntents')
      AND i.name=N'UX_ClosureIntent_ActivePractice' AND i.is_unique=1 AND i.has_filter=1 AND i.is_disabled=0
      AND EXISTS(SELECT 1 FROM sys.index_columns ic JOIN sys.columns col ON col.object_id=ic.object_id AND col.column_id=ic.column_id
          WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal=1 AND col.name=N'PracticeId')
      AND 1=(SELECT COUNT(*) FROM sys.index_columns ic WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0)
      AND LOWER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(filter_definition,N'[',N''),N']',N''),N'(',N''),N')',N''),N' ',N''))=N'completedatutcisnull') THEN 0
 WHEN COL_LENGTH(N'dbo.StudentPractices',N'GradeRevision') IS NULL
   AND COL_LENGTH(N'dbo.PracticeClosureIntents',N'RequiresRemote') IS NULL
   AND COL_LENGTH(N'dbo.PracticeClosureIntents',N'ExpectedGradeRevision') IS NULL
   AND NOT EXISTS(SELECT 1 FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.PracticeGradeActivation')
   AND EXISTS(SELECT 1 FROM Checked WHERE parent_object_id=OBJECT_ID(N'dbo.PracticeClosureIntents')
      AND name=N'CK_ClosureIntent_Operation' AND is_disabled=0 AND is_not_trusted=0
      AND Expr IN(N'operationin1,2',N'operation=1oroperation=2',N'operation=2oroperation=1'))
   AND NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE name IN
      (N'CK_ClosureIntent_GradeDormant',N'CK_StudentPractice_GradeRevisionDormant',N'CK_ClosureIntent_GradePayload',N'CK_ClosureIntent_OperationV1'))
   AND NOT EXISTS(SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId=N'202612261615000_AddPracticeGradeIntents' AND ContextKey=N'itexam_v2.Migrations.Configuration') THEN 1
 WHEN COL_LENGTH(N'dbo.StudentPractices',N'GradeRevision') IS NULL
   OR COL_LENGTH(N'dbo.PracticeClosureIntents',N'RequiresRemote') IS NULL
   OR COL_LENGTH(N'dbo.PracticeClosureIntents',N'ExpectedGradeRevision') IS NULL
   OR COL_LENGTH(N'dbo.PracticeClosureIntents',N'AppliedGradeRevision') IS NULL
   OR NOT EXISTS(SELECT 1 FROM dbo.__MigrationHistory WHERE MigrationId=N'202612261615000_AddPracticeGradeIntents' AND ContextKey=N'itexam_v2.Migrations.Configuration')
   OR NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'dbo.PracticeClosureIntents')
      AND name=N'CK_ClosureIntent_GradePayload' AND is_disabled=0 AND is_not_trusted=0)
   OR NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'dbo.PracticeClosureIntents')
      AND name=N'CK_ClosureIntent_Outcome' AND is_disabled=0 AND is_not_trusted=0)
   OR NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'dbo.StudentPractices')
      AND name=N'CK_StudentPractice_GradeRevision' AND is_disabled=0 AND is_not_trusted=0) THEN 0
 WHEN NOT EXISTS(SELECT 1 FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.PracticeGradeActivation')
   AND EXISTS(SELECT 1 FROM Checked WHERE parent_object_id=OBJECT_ID(N'dbo.PracticeClosureIntents')
      AND name=N'CK_ClosureIntent_Operation' AND is_disabled=0 AND is_not_trusted=0
      AND Expr IN(N'operationin1,2',N'operation=1oroperation=2',N'operation=2oroperation=1'))
   AND EXISTS(SELECT 1 FROM Checked WHERE parent_object_id=OBJECT_ID(N'dbo.PracticeClosureIntents')
      AND name=N'CK_ClosureIntent_GradeDormant' AND is_disabled=0 AND is_not_trusted=0 AND Expr=N'operation<>3')
   AND EXISTS(SELECT 1 FROM Checked WHERE parent_object_id=OBJECT_ID(N'dbo.StudentPractices')
      AND name=N'CK_StudentPractice_GradeRevisionDormant' AND is_disabled=0 AND is_not_trusted=0 AND Expr=N'graderevision=0')
   AND NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE name=N'CK_ClosureIntent_OperationV1') THEN 2
 WHEN EXISTS(SELECT 1 FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.PracticeGradeActivation'
      AND TRY_CONVERT(int,value)=1)
   AND NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE name IN
      (N'CK_ClosureIntent_Operation',N'CK_ClosureIntent_GradeDormant',N'CK_StudentPractice_GradeRevisionDormant'))
   AND EXISTS(SELECT 1 FROM Checked WHERE parent_object_id=OBJECT_ID(N'dbo.PracticeClosureIntents')
      AND name=N'CK_ClosureIntent_OperationV1' AND is_disabled=0 AND is_not_trusted=0 AND Expr IN(
         N'operationin1,2,3',N'operation=1oroperation=2oroperation=3',N'operation=1oroperation=3oroperation=2',
         N'operation=2oroperation=1oroperation=3',N'operation=2oroperation=3oroperation=1',
         N'operation=3oroperation=1oroperation=2',N'operation=3oroperation=2oroperation=1')) THEN 3
 ELSE 0 END").SingleAsync(stopping);
                return (GradeSchemaMode)value;
            }
            catch(Exception ex) when (!(ex is OperationCanceledException))
            {
                SafeErrors.Report(ex,"Practice.GradeSchema");
                return GradeSchemaMode.Unknown;
            }
        }
        internal static async Task<GradeAdmissionMode> ModeAsync(ItExamDbContext db,CancellationToken stopping=default)
            => QaIsolation.Enabled ? GradeAdmissionMode.Unavailable :
                Decide(await ReadSchemaAsync(db,stopping),ConfigurationManager.AppSettings[Setting]);
    }

    internal sealed class PracticeGradeTicket
    {
        internal Guid Nonce { get; set; }
        internal DateTime IssuedAtUtc { get; set; }
        internal DateTime ExpiresAtUtc { get; set; }
        internal bool Admission { get; set; }
        internal PracticeGradeContext Context { get; set; }
    }

    // Binary v1, bounded, authenticated/encrypted; exact SQL legacy datetime
    // ticks are preserved without local/UTC reinterpretation. No plaintext hash.
    internal static class PracticeGradeToken
    {
        private const string Purpose="ITExam.WorkspaceGrade.Context.v1";
        private const int MaxToken=16384, MaxPlain=8192;
        private static readonly UTF8Encoding Utf8=new UTF8Encoding(false,true);
        internal static string Issue(PracticeGradeTicket ticket) =>
            Encode(ticket, bytes=>MachineKey.Protect(bytes,Purpose));
        internal static bool TryRead(string token,UserSessionModel actor,int practiceId,Guid nonce,out PracticeGradeTicket ticket) =>
            Decode(token,actor,practiceId,nonce,bytes=>MachineKey.Unprotect(bytes,Purpose),out ticket);

        private static bool Flag(BinaryReader r)
        {
            byte value=r.ReadByte();if(value>1)throw new InvalidDataException();return value==1;
        }
        private static void NullableInt(BinaryWriter w,int? value){w.Write(value.HasValue);if(value.HasValue)w.Write(value.Value);}
        private static int? NullableInt(BinaryReader r)=>Flag(r)?(int?)r.ReadInt32():null;
        private static void NullableTime(BinaryWriter w,DateTime? value){w.Write(value.HasValue);if(value.HasValue)w.Write(value.Value.Ticks);}
        private static DateTime? NullableTime(BinaryReader r)=>Flag(r)?(DateTime?)new DateTime(r.ReadInt64(),DateTimeKind.Unspecified):null;
        private static void NullableGuid(BinaryWriter w,Guid? value){w.Write(value.HasValue);if(value.HasValue)w.Write(value.Value.ToByteArray());}
        private static Guid? NullableGuid(BinaryReader r)=>Flag(r)?(Guid?)new Guid(r.ReadBytes(16)):null;
        private static void Str(BinaryWriter w,string value,int length)
        {
            if(value!=null&&value.Length>length)throw new ArgumentException();
            w.Write(value!=null);if(value!=null)w.Write(value);
        }
        private static string Str(BinaryReader r,int length)
        {
            if(!Flag(r))return null;
            string value=r.ReadString();if(value.Length>length)throw new ArgumentException();
            return value;
        }
        internal static string Encode(PracticeGradeTicket t,Func<byte[],byte[]> protect)
        {
            if(!Valid(t))return null;
            try
            {
                using(var stream=new MemoryStream())
                using(var w=new BinaryWriter(stream,Utf8,true))
                {
                    var c=t.Context;var s=c.Snapshot;var x=s.Closure;
                    w.Write(1);w.Write(t.Nonce.ToByteArray());w.Write(t.IssuedAtUtc.Ticks);w.Write(t.ExpiresAtUtc.Ticks);w.Write(t.Admission);
                    w.Write(c.ActorId);NullableInt(w,c.ActorSchool);NullableInt(w,c.ActorClass);
                    w.Write(x.PracticeId);w.Write(x.StudentId);w.Write(x.SchoolId);w.Write(x.TopicId);w.Write(x.SubjectId);NullableInt(w,x.ClassId);
                    w.Write(x.AppType);w.Write(x.StorageVersion);NullableGuid(w,x.OpenGeneration);
                    Str(w,x.CloudFileId,128);Str(w,x.DrawingFileId,128);Str(w,x.PermissionId,64);
                    NullableTime(w,x.ExpectedEditExpiresAt);NullableTime(w,x.ExpectedClosedAt);NullableTime(w,x.ExpectedGradedAt);
                    w.Write(x.ExpectedStatus);w.Write(x.ExpectedAccessMode);w.Write(s.Revision);
                    w.Write(s.Score.HasValue);if(s.Score.HasValue)w.Write(s.Score.Value);
                    Str(w,s.Feedback,1000);NullableInt(w,s.GradedByUserId);w.Flush();
                    if(stream.Length>MaxPlain)return null;
                    var encrypted=protect(stream.ToArray());
                    string token=encrypted==null?null:HttpServerUtility.UrlTokenEncode(encrypted);
                    return token!=null&&token.Length<=MaxToken?token:null;
                }
            }
            catch(Exception ex) when(IsTicketError(ex)){return null;}
        }
        internal static bool Decode(string token,UserSessionModel actor,int practiceId,Guid nonce,
            Func<byte[],byte[]> unprotect,out PracticeGradeTicket t)
        {
            t=null;
            if(actor==null||practiceId<=0||nonce==Guid.Empty||string.IsNullOrEmpty(token)||token.Length>MaxToken)return false;
            try
            {
                byte[] encoded=HttpServerUtility.UrlTokenDecode(token),clear=encoded==null?null:unprotect(encoded);
                if(clear==null||clear.Length>MaxPlain)return false;
                using(var stream=new MemoryStream(clear,false))
                using(var r=new BinaryReader(stream,Utf8))
                {
                    if(r.ReadInt32()!=1)return false;
                    var ticket=new PracticeGradeTicket{Nonce=new Guid(r.ReadBytes(16)),
                        IssuedAtUtc=new DateTime(r.ReadInt64(),DateTimeKind.Utc),
                        ExpiresAtUtc=new DateTime(r.ReadInt64(),DateTimeKind.Utc),Admission=Flag(r)};
                    int id=r.ReadInt32();int? school=NullableInt(r),cls=NullableInt(r);
                    var x=new PracticeClosureSnapshot{PracticeId=r.ReadInt32(),StudentId=r.ReadInt32(),SchoolId=r.ReadInt32(),
                        TopicId=r.ReadInt32(),SubjectId=r.ReadInt32(),ClassId=NullableInt(r),AppType=r.ReadInt32(),StorageVersion=r.ReadInt32(),
                        OpenGeneration=NullableGuid(r),CloudFileId=Str(r,128),DrawingFileId=Str(r,128),PermissionId=Str(r,64),
                        ExpectedEditExpiresAt=NullableTime(r),ExpectedClosedAt=NullableTime(r),ExpectedGradedAt=NullableTime(r),
                        ExpectedStatus=r.ReadInt32(),ExpectedAccessMode=r.ReadInt32()};
                    long revision=r.ReadInt64();decimal? score=Flag(r)?(decimal?)r.ReadDecimal():null;
                    ticket.Context=new PracticeGradeContext(new PracticeGradeSnapshot(x,revision,score,Str(r,1000),NullableInt(r)),id,school,cls);
                    if(stream.Position!=stream.Length||!Valid(ticket)||ticket.Nonce!=nonce||x.PracticeId!=practiceId||
                        !ticket.Context.MatchesActor(actor))return false;
                    t=ticket;return true;
                }
            }
            catch(Exception ex) when(IsTicketError(ex)){return false;}
        }
        // MachineKey can be unavailable/misconfigured on a node. No token/key
        // material, config error detail, exception message or fallback is exposed.
        private static bool IsTicketError(Exception ex) => ex is ArgumentException||ex is FormatException||
            ex is CryptographicException||ex is IOException||ex is InvalidDataException||ex is OverflowException||
            ex is ConfigurationErrorsException||ex is HttpException||ex is InvalidOperationException||
            ex is NotSupportedException||ex is System.Security.SecurityException||ex is TypeInitializationException;
        private static bool Valid(PracticeGradeTicket t)
        {
            var c=t?.Context;var x=c?.Snapshot?.Closure;
            return x!=null&&t.Nonce!=Guid.Empty&&t.IssuedAtUtc.Kind==DateTimeKind.Utc&&t.ExpiresAtUtc.Kind==DateTimeKind.Utc&&
                t.IssuedAtUtc<=t.ExpiresAtUtc&&t.ExpiresAtUtc-t.IssuedAtUtc==TimeSpan.FromMinutes(30)&&
                c.ActorId>0&&c.ActorSchool==x.SchoolId&&x.SchoolId>0&&(!c.ActorClass.HasValue||c.ActorClass>0)&&
                x.PracticeId>0&&x.StudentId>0&&x.TopicId>0&&x.SubjectId>0&&(!x.ClassId.HasValue||x.ClassId>0)&&
                x.AppType>=1&&x.AppType<=4&&(x.StorageVersion==1||x.StorageVersion==2)&&x.OpenGeneration!=Guid.Empty&&
                x.ExpectedStatus>=1&&x.ExpectedStatus<=4&&x.ExpectedAccessMode>=0&&x.ExpectedAccessMode<=3&&
                PracticeGradePolicy.TryNextRevision(c.Snapshot.Revision,out _);
        }
    }

    internal sealed class PracticeGradeAdmission
    {
        internal PracticeGradeContext Current {get;set;}
        internal DateTime IssuedAtUtc {get;set;}
        internal PracticeGradeContext Recovery {get;set;}
        internal PracticeGradeReceipt Receipt {get;set;}
        internal PracticeGradeValue Requested {get;set;}
        internal bool OtherActive {get;set;}
    }

    internal static class PracticeGradeTransport
    {
        internal const string Unavailable="Chấm điểm đang tạm dừng. Vui lòng tải lại hoặc liên hệ quản trị viên.";
        internal static object ReceiptData(PracticeGradeReceipt r)=>new {
            Status=r.Status.ToString(),r.IsSuccess,r.DefinitiveNoIntent,r.ReloadRequired,r.RequestId,r.PracticeId,r.ExpectedGradeRevision,
            r.AppliedGradeRevision,r.Score,TeacherFeedback=r.Feedback,
            AppliedAtUtc=r.AppliedAtUtc?.ToString("O",CultureInfo.InvariantCulture),r.Indeterminate,r.Message
        };
        internal static object ContextData(PracticeGradeAdmission admission,GradeAdmissionMode mode)
        {
            var current=admission.Current;
            var ctx=admission.Recovery??current;
            var nonce=admission.Receipt?.RequestId??Guid.NewGuid();
            bool admit=admission.Recovery==null&&mode==GradeAdmissionMode.Enabled&&!admission.OtherActive;
            bool issue=admit||admission.Recovery!=null;
            var now=admission.IssuedAtUtc;
            string token=issue?PracticeGradeToken.Issue(new PracticeGradeTicket{Context=ctx,Nonce=nonce,
                IssuedAtUtc=now,ExpiresAtUtc=now.AddMinutes(30),Admission=admit}):null;
            return new {
                Mode=mode.ToString(),PracticeId=current.Snapshot.Closure.PracticeId,
                Score=current.Snapshot.Score,TeacherFeedback=current.Snapshot.Feedback,
                Revision=current.Snapshot.Revision.ToString(CultureInfo.InvariantCulture),
                ContextToken=token,RequestId=token==null?(Guid?)null:nonce,
                CanEdit=admit&&token!=null,IsBlocked=admission.OtherActive||issue&&token==null,
                Pending=admission.Receipt==null?null:ReceiptData(admission.Receipt),
                RequestedScore=admission.Requested?.Score?.ToString("0.##",CultureInfo.InvariantCulture),
                RequestedFeedback=admission.Requested?.Feedback
            };
        }
    }
}
