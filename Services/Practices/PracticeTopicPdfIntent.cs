using System;
using System.Data;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using itexam_v2.Models.Practices;
using itexam_v2.Helpers.Security;

namespace itexam_v2.Services.Practices
{
    // Internal, deliberately unwired primitive. No real provider implements this
    // interface. Schema51 remains dormant; never invoke from an old topic endpoint.
    internal interface ITopicPdfStaging
    {
        Task<TopicPdfFolderProof> FindExistingFolderAsync(int schoolId,string schoolCode);
        Task<string> AllocateIdAsync();
        Task CreateIfAbsentAsync(TopicPdfCreate request);
        Task<TopicPdfFileProof> ReadExactAsync(TopicPdfRead expected);
    }

    internal sealed class TopicPdfFolderProof
    {
        internal int SchoolId;
        internal string SchoolCode,Id;
        internal bool ExactSchoolPath,NativeFolder,OwnedByMe,OwnerOnly,NonShared,NotTrashed,WritersCannotShare;
    }

    internal sealed class TopicPdfCreate
    {
        internal int TopicId,SchoolId;
        internal Guid RequestId;
        internal string Id,FolderId,Name,SchoolCode;
        internal string MimeType=>PracticeInstructionUpload.PdfMimeType;
        internal string MarkerRole=>TopicPdfPolicy.MarkerRole;
        internal byte[] Bytes,Sha256;
    }

    // Expected identity is derived from the durable journal and fresh scope,
    // never accepted from provider-returned marker fields.
    internal sealed class TopicPdfRead
    {
        internal int TopicId,SchoolId,Length;
        internal Guid RequestId;
        internal string Id,FolderId,SchoolCode;
        internal byte[] Sha256;
    }

    internal sealed class TopicPdfFileProof
    {
        internal Guid RequestId;
        internal int TopicId,SchoolId,Length;
        internal string Id,FolderId,MimeType,MarkerRole;
        internal byte[] Sha256;
        internal bool ExactParent,OwnedByMe,OwnerOnly,NonShared,NotTrashed,WritersCannotShare;
    }

    internal sealed class TopicPdfSnapshot
    {
        internal int TopicId,SchoolId,SubjectId,Grade,AppType,Duration,CreatedBy;
        internal string SchoolCode,Title,Html,InstructionId,InstructionName,TemplateId,TemplateName;
        internal bool Published;
        internal DateTime CreatedAt;
        internal byte[] Version;
        internal TopicPdfSnapshot Copy(){var copy=(TopicPdfSnapshot)MemberwiseClone();copy.Version=Version==null?null:(byte[])Version.Clone();return copy;}
        internal bool Exact(TopicPdfSnapshot x) => x!=null && TopicId==x.TopicId && SchoolId==x.SchoolId &&
            SubjectId==x.SubjectId && Grade==x.Grade && AppType==x.AppType && Duration==x.Duration && CreatedBy==x.CreatedBy &&
            Title==x.Title && Html==x.Html && InstructionId==x.InstructionId && InstructionName==x.InstructionName &&
            TemplateId==x.TemplateId && TemplateName==x.TemplateName && Published==x.Published && CreatedAt==x.CreatedAt &&
            TopicPdfPolicy.BytesEqual(Version,x.Version);
    }

    internal sealed class PreparedTopicPdf
    {
        private readonly TopicPdfSnapshot _prior;
        private readonly byte[] _bytes,_sha;
        internal TopicPdfSnapshot Prior=>_prior.Copy();
        internal int Grade{get;}
        internal int Duration{get;}
        internal string Title{get;}
        internal string Html{get;}
        internal string PdfName{get;}
        internal int Length=>_bytes.Length;
        internal byte[] Bytes=>(byte[])_bytes.Clone();
        internal byte[] Sha256=>(byte[])_sha.Clone();
        // Only validated direct-PDF input can construct this object.
        private PreparedTopicPdf(TopicPdfSnapshot prior,int grade,int duration,string title,string html,string name,byte[] bytes)
        {_prior=prior.Copy();Grade=grade;Duration=duration;Title=title;Html=html;PdfName=name;_bytes=(byte[])bytes.Clone();_sha=TopicPdfPolicy.Digest(_bytes);}
        internal static PreparedTopicPdf Create(TopicPdfSnapshot prior,PracticeTopicUpsertViewModel model,string name,Stream input)
        {
            prior=prior?.Copy();
            if(prior==null || prior.Version==null || prior.Version.Length!=8 || prior.SchoolId<=0 || prior.SubjectId<=0 ||
                prior.Html?.Length>RichTextHtml.MaxLength || model==null || model.Id!=prior.TopicId ||
                (model.SchoolId.HasValue && model.SchoolId!=prior.SchoolId) || (model.SubjectId.HasValue && model.SubjectId!=prior.SubjectId) ||
                (int)model.AppType!=prior.AppType || model.RemoveTemplate || input==null ||
                string.IsNullOrWhiteSpace(name) || !name.EndsWith(".pdf",StringComparison.OrdinalIgnoreCase) ||
                (int)model.Grade<1 || (int)model.Grade>12 || string.IsNullOrWhiteSpace(model.Title) || model.Title.Trim().Length>300)
                throw new InvalidDataException("Không thể lưu bản PDF với dữ liệu hiện tại.");
            if(!RichTextHtml.TrySanitize(model.InstructionsHtml,out string html))throw new InvalidDataException("Nội dung hướng dẫn không hợp lệ.");
            var upload=PracticeInstructionUpload.Read(name,input);
            if(upload.SourceMimeType!=PracticeInstructionUpload.PdfMimeType || upload.ConversionMimeType!=null)
                throw new InvalidDataException("Chỉ hỗ trợ bản PDF trực tiếp.");
            return new PreparedTopicPdf(prior,(int)model.Grade,model.DefaultDurationMinutes<5||model.DefaultDurationMinutes>180?45:model.DefaultDurationMinutes,
                model.Title.Trim(),model.InstructionsHtml==null?null:html,upload.FileName,upload.Bytes);
        }
    }

    internal enum TopicPdfState { Denied=-1,Pending=0,Applied=1,Hold=2,NoEffect=3 }
    internal sealed class TopicPdfReceipt
    {
        internal Guid RequestId;
        internal int TopicId;
        internal TopicPdfState State;
        internal byte[] AppliedVersion;
    }

    internal static class TopicPdfPolicy
    {
        internal const string MarkerRole="topic-instruction-pdf";
        internal static bool BytesEqual(byte[] a,byte[] b) => a!=null && b!=null && a.SequenceEqual(b);
        internal static byte[] Digest(byte[] bytes) { using(var sha=SHA256.Create())return sha.ComputeHash(bytes); }
        internal static bool DriveId(string id)=>id!=null && id.Length<=128 && Regex.IsMatch(id,@"\A[A-Za-z0-9_-]+\z");
        internal static bool Folder(TopicPdfFolderProof f,TopicPdfSnapshot current) => f!=null && current!=null &&
            f.SchoolId==current.SchoolId && f.SchoolCode==current.SchoolCode && DriveId(f.Id) &&
            f.ExactSchoolPath && f.NativeFolder && f.OwnedByMe && f.OwnerOnly && f.NonShared && f.NotTrashed && f.WritersCannotShare;
        internal static bool File(TopicPdfFileProof f,Guid request,int topic,int school,string id,string folder,int length,byte[] sha) =>
            f!=null && f.RequestId==request && f.TopicId==topic && f.SchoolId==school && f.Id==id && f.FolderId==folder &&
            f.MimeType==PracticeInstructionUpload.PdfMimeType && f.MarkerRole==MarkerRole && f.Length==length && BytesEqual(f.Sha256,sha) &&
            f.ExactParent && f.OwnedByMe && f.OwnerOnly && f.NonShared && f.NotTrashed && f.WritersCannotShare;

        // Validation and hashing are deliberately outside the admission transaction.
        // The future transport must route only an existing-topic, direct-PDF, no-template form here.
        internal static PreparedTopicPdf Prepare(TopicPdfSnapshot prior,PracticeTopicUpsertViewModel model,string name,Stream input)
            =>PreparedTopicPdf.Create(prior,model,name,input);
    }

    internal sealed class PracticeTopicPdfIntent
    {
        private readonly string _cs;
        private readonly ITopicPdfStaging _staging;
        internal PracticeTopicPdfIntent(string cs,ITopicPdfStaging staging){_cs=cs;_staging=staging??throw new ArgumentNullException(nameof(staging));}

        // Exact existing topic access: teacher's primary positive subject (or 1) or
        // active assignment to an active class in their school. No other role can
        // gain authority from an intent or caller-selected school.
        private const string CurrentSql=@"
SELECT t.Id,t.SchoolId,t.SubjectId,t.AuthoringVersion,t.Grade,t.AppType,t.Title,t.InstructionsHtml,
 t.InstructionFileId,t.InstructionFileName,t.TemplateFileId,t.UploadedTemplateName,t.DefaultDurationMinutes,
 t.IsPublished,t.CreatedByUserId,t.CreatedAt,s.SchoolCode
FROM dbo.PracticeTopics t WITH(UPDLOCK,HOLDLOCK)
JOIN dbo.Schools s ON s.Id=t.SchoolId
JOIN dbo.Users u ON u.Id=@actor AND u.Role=2 AND u.IsActive=1 AND u.SchoolId=t.SchoolId
WHERE t.Id=@topic AND t.SchoolId>0 AND t.SubjectId>0 AND
 (t.SubjectId=CASE WHEN u.SubjectId>0 THEN u.SubjectId ELSE 1 END OR EXISTS
 (SELECT 1 FROM dbo.TeacherClassAssignments a JOIN dbo.Classes c ON c.Id=a.ClassId
 WHERE a.TeacherId=u.Id AND a.IsActive=1 AND c.IsActive=1 AND c.SchoolId=u.SchoolId AND a.SubjectId=t.SubjectId));";

        private sealed class Row
        {
            internal Guid Request;
            internal int Actor,State,Grade,Duration,Length,Attempts;
            internal string Title,Html,Name,Folder,File;
            internal TopicPdfSnapshot Prior;
            internal byte[] Sha,AppliedVersion;
            internal Guid? Lease;
            internal DateTime? LeaseUntil,Available,Verified;
            internal bool Indeterminate;
        }

        private static SqlParameter Param(string name,SqlDbType type,object value,int size=0)
        {
            var p=new SqlParameter(name,type){Value=value??DBNull.Value};if(size!=0)p.Size=size;if(type==SqlDbType.DateTime2)p.Scale=7;return p;
        }
        private static SqlParameter Int(string n,int v)=>Param(n,SqlDbType.Int,v);
        private static SqlParameter GuidArg(string n,Guid v)=>Param(n,SqlDbType.UniqueIdentifier,v);
        private static SqlParameter Text(string n,string v,int size=-1)=>Param(n,SqlDbType.NVarChar,v,size);
        private static SqlParameter Id(string n,string v)=>Param(n,SqlDbType.VarChar,v,128);
        private static SqlParameter Bin(string n,byte[] v,int size=-1)=>Param(n,SqlDbType.VarBinary,v,size);
        private static SqlParameter UtcArg(string n,DateTime v)=>Param(n,SqlDbType.DateTime2,v);
        private static SqlCommand Cmd(SqlConnection c,SqlTransaction tx,string sql,params SqlParameter[] args)
        {
            var cmd=new SqlCommand(sql,c,tx){CommandTimeout=15};cmd.Parameters.AddRange(args);return cmd;
        }
        private static int Exec(SqlConnection c,SqlTransaction tx,string sql,params SqlParameter[] args)
        { using(var cmd=Cmd(c,tx,sql,args))return cmd.ExecuteNonQuery(); }
        private static object Scalar(SqlConnection c,SqlTransaction tx,string sql,params SqlParameter[] args)
        { using(var cmd=Cmd(c,tx,sql,args))return cmd.ExecuteScalar(); }
        private T Tx<T>(Func<SqlConnection,SqlTransaction,T> run)
        {
            using(var c=new SqlConnection(_cs))
            {
                c.Open();
                using(var tx=c.BeginTransaction(IsolationLevel.Serializable))
                {
                    T result=run(c,tx);tx.Commit();return result;
                }
            }
        }
        private static DateTime Utc(SqlConnection c,SqlTransaction tx)=>(DateTime)Scalar(c,tx,"SELECT SYSUTCDATETIME()");
        private static string S(SqlDataReader r,int i)=>r.IsDBNull(i)?null:r.GetString(i);
        private static byte[] B(SqlDataReader r,int i)=>r.IsDBNull(i)?null:(byte[])r.GetValue(i);
        private static DateTime? D(SqlDataReader r,int i)=>r.IsDBNull(i)?(DateTime?)null:r.GetDateTime(i);
        private static Guid? G(SqlDataReader r,int i)=>r.IsDBNull(i)?(Guid?)null:r.GetGuid(i);
        private static TopicPdfSnapshot ReadSnapshot(SqlDataReader r,int start,string schoolCode)
        {
            // Order: topic/school/subject/version, then exact PracticeTopic scalar fields.
            int i=start;return new TopicPdfSnapshot{TopicId=r.GetInt32(i++),SchoolId=r.GetInt32(i++),SubjectId=r.GetInt32(i++),
                Version=B(r,i++),Grade=r.GetInt32(i++),AppType=r.GetInt32(i++),Title=S(r,i++),Html=S(r,i++),
                InstructionId=S(r,i++),InstructionName=S(r,i++),TemplateId=S(r,i++),TemplateName=S(r,i++),Duration=r.GetInt32(i++),
                Published=r.GetBoolean(i++),CreatedBy=r.GetInt32(i++),CreatedAt=r.GetDateTime(i),SchoolCode=schoolCode};
        }
        private static TopicPdfSnapshot Current(SqlConnection c,SqlTransaction tx,int actor,int topic)
        {
            // Projection includes current school code only as a folder resolution input.
            using(var cmd=Cmd(c,tx,CurrentSql,Int("@actor",actor),Int("@topic",topic)))
            using(var r=cmd.ExecuteReader())return r.Read()?ReadSnapshot(r,0,S(r,16)):null;
        }
        internal TopicPdfSnapshot Capture(int actor,int topic)=>Tx((c,tx)=>Current(c,tx,actor,topic));

        private static Row Find(SqlConnection c,SqlTransaction tx,int actor,int topic,Guid request)
        {
            using(var cmd=Cmd(c,tx,@"
SELECT RequestId,ActorId,State,RequestedGrade,RequestedDurationMinutes,RequestedTitle,RequestedInstructionsHtml,RequestedPdfName,
 PayloadLength,PayloadSha256,FolderId,AllocatedFileId,Attempts,LeaseToken,LeaseUntilUtc,AvailableAtUtc,VerifiedAtUtc,Indeterminate,AppliedVersion,
 TopicId,SchoolId,SubjectId,ExpectedVersion,PriorGrade,PriorAppType,PriorTitle,PriorInstructionsHtml,PriorInstructionFileId,
 PriorInstructionFileName,PriorTemplateFileId,PriorUploadedTemplateName,PriorDurationMinutes,PriorIsPublished,PriorCreatedByUserId,PriorCreatedAt
FROM dbo.PracticeTopicPdfIntents WITH(UPDLOCK,HOLDLOCK)
WHERE RequestId=@r AND TopicId=@topic AND ActorId=@actor",GuidArg("@r",request),Int("@topic",topic),Int("@actor",actor)))
            using(var r=cmd.ExecuteReader())return r.Read()?new Row{Request=r.GetGuid(0),Actor=r.GetInt32(1),State=r.GetByte(2),
                Grade=r.GetInt32(3),Duration=r.GetInt32(4),Title=S(r,5),Html=S(r,6),Name=S(r,7),Length=r.GetInt32(8),Sha=B(r,9),
                Folder=S(r,10),File=S(r,11),Attempts=r.GetInt32(12),Lease=G(r,13),LeaseUntil=D(r,14),Available=D(r,15),
                Verified=D(r,16),Indeterminate=r.GetBoolean(17),AppliedVersion=B(r,18),Prior=ReadSnapshot(r,19,null)}:null;
        }

        private static TopicPdfReceipt Result(int topic,Guid request,TopicPdfState state,byte[] version=null)=>
            new TopicPdfReceipt{TopicId=topic,RequestId=request,State=state,AppliedVersion=version};
        private static TopicPdfReceipt Result(Row r)=>Result(r.Prior.TopicId,r.Request,r.State==4?TopicPdfState.Hold:(TopicPdfState)r.State,r.AppliedVersion);
        private static bool SameScope(TopicPdfSnapshot current,Row r)=>current!=null&&r!=null&&current.SchoolId==r.Prior.SchoolId&&current.SubjectId==r.Prior.SubjectId;
        private static bool SameRequest(Row r,PreparedTopicPdf p)=>r.Prior.Exact(p.Prior)&&r.Grade==p.Grade&&r.Duration==p.Duration&&r.Title==p.Title&&r.Html==p.Html&&r.Name==p.PdfName&&
            r.Length==p.Length&&TopicPdfPolicy.BytesEqual(r.Sha,p.Sha256);

        internal TopicPdfReceipt Receipt(int actor,int topic,Guid request)=>Tx((c,tx)=>{
            var current=Current(c,tx,actor,topic);var r=current==null?null:Find(c,tx,actor,topic,request);
            return SameScope(current,r)?Result(r):Result(topic,request,TopicPdfState.Denied);
        });

        internal TopicPdfReceipt Admit(int actor,Guid request,PreparedTopicPdf p)
        {
            int topic=p?.Prior?.TopicId??0;
            if(request==Guid.Empty||topic<=0||actor<=0)return Result(topic,request,TopicPdfState.Denied);
            byte[] bytes=p.Bytes,sha=p.Sha256;
            if(!TopicPdfPolicy.BytesEqual(TopicPdfPolicy.Digest(bytes),sha))return Result(topic,request,TopicPdfState.Denied);
            try
            {
                return Tx((c,tx)=>{
                    var current=Current(c,tx,actor,topic);if(current==null)return Result(topic,request,TopicPdfState.Denied);
                    var existing=Find(c,tx,actor,topic,request);
                    if(existing!=null)return SameScope(current,existing)&&SameRequest(existing,p)?Result(existing):Result(topic,request,TopicPdfState.Denied);
                    if(!current.Exact(p.Prior))return Result(topic,request,TopicPdfState.Denied);
                    if((int)Scalar(c,tx,"SELECT COUNT(*) FROM dbo.PracticeTopicPdfIntents WITH(UPDLOCK,HOLDLOCK) WHERE TopicId=@topic AND CompletedAtUtc IS NULL",Int("@topic",topic))!=0)
                        return Result(topic,request,TopicPdfState.Denied);
                    var now=Utc(c,tx);
                    Exec(c,tx,@"
INSERT dbo.PracticeTopicPdfIntents(RequestId,TopicId,SchoolId,SubjectId,ActorId,ActorSchoolId,ActorRole,ExpectedVersion,
 PriorGrade,PriorAppType,PriorTitle,PriorInstructionsHtml,PriorInstructionFileId,PriorInstructionFileName,PriorTemplateFileId,PriorUploadedTemplateName,
 PriorDurationMinutes,PriorIsPublished,PriorCreatedByUserId,PriorCreatedAt,RequestedGrade,RequestedTitle,RequestedDurationMinutes,
 RequestedInstructionsHtml,RequestedPdfName,Payload,PayloadLength,PayloadSha256,CreatedAtUtc,AvailableAtUtc)
VALUES(@r,@topic,@school,@subject,@actor,@school,2,@version,@pg,@app,@pt,@ph,@pi,@pin,@tpl,@tpln,@pd,@pub,@createdBy,@createdAt,
 @grade,@title,@duration,@html,@name,@bytes,@length,@sha,@now,@now)",
 GuidArg("@r",request),Int("@topic",topic),Int("@school",current.SchoolId),Int("@subject",current.SubjectId),Int("@actor",actor),
 Bin("@version",current.Version,8),Int("@pg",current.Grade),Int("@app",current.AppType),Text("@pt",current.Title,300),Text("@ph",current.Html),
 Id("@pi",current.InstructionId),Text("@pin",current.InstructionName,200),Id("@tpl",current.TemplateId),Text("@tpln",current.TemplateName,200),
 Int("@pd",current.Duration),Param("@pub",SqlDbType.Bit,current.Published),Int("@createdBy",current.CreatedBy),Param("@createdAt",SqlDbType.DateTime,current.CreatedAt),
 Int("@grade",p.Grade),Text("@title",p.Title,300),Int("@duration",p.Duration),Text("@html",p.Html),Text("@name",p.PdfName,200),
 Bin("@bytes",bytes),Int("@length",bytes.Length),Bin("@sha",sha,32),UtcArg("@now",now));
                    return Result(topic,request,TopicPdfState.Pending);
                });
            }
            catch(SqlException)
            {
                // Exact replay after uncertain admission commit, without broadening scope.
                try{return Tx((c,tx)=>{var current=Current(c,tx,actor,topic);var r=current==null?null:Find(c,tx,actor,topic,request);
                    return SameScope(current,r)&&SameRequest(r,p)?Result(r):Result(topic,request,TopicPdfState.Denied);});}
                catch(SqlException){return Result(topic,request,TopicPdfState.Hold);}
            }
        }

        private static bool Leased(Row r,Guid lease,DateTime utc)=>r!=null&&r.State==0&&r.Lease==lease&&r.LeaseUntil>utc;
        private const string LeaseWhere=" WHERE RequestId=@r AND TopicId=@topic AND ActorId=@actor AND State=0 AND LeaseToken=@lease";
        private const string LiveLeaseWhere=LeaseWhere+" AND LeaseUntilUtc>SYSUTCDATETIME()";
        private static SqlParameter[] LeaseArgs(int actor,int topic,Guid request,Guid lease,params SqlParameter[] extra)=>
            new[]{GuidArg("@r",request),Int("@topic",topic),Int("@actor",actor),GuidArg("@lease",lease)}.Concat(extra).ToArray();

        // A hold is a containment-only record change. Even if teacher scope is
        // revoked after dispatch, it may safely stop *this exact existing lease*;
        // it cannot apply a topic edit or return old private metadata.
        private void Stop(int actor,int topic,Guid request,Guid lease,bool noEffect)
        {
            Tx((c,tx)=>{
                var r=Find(c,tx,actor,topic,request);
                if(r==null||r.State!=0||r.Lease!=lease)return false;
                bool safe=noEffect&&r.File==null&&r.Attempts==0;
                Exec(c,tx,safe?
                    "UPDATE dbo.PracticeTopicPdfIntents SET State=3,CompletedAtUtc=SYSUTCDATETIME(),Payload=NULL,AvailableAtUtc=NULL,LeaseToken=NULL,LeaseUntilUtc=NULL"+LeaseWhere:
                    "UPDATE dbo.PracticeTopicPdfIntents SET State=2,Indeterminate=CASE WHEN Attempts>0 THEN 1 ELSE Indeterminate END,AvailableAtUtc=NULL,LeaseToken=NULL,LeaseUntilUtc=NULL"+LeaseWhere,
                    LeaseArgs(actor,topic,request,lease));
                return true;
            });
        }
        private TopicPdfReceipt SafeStop(int actor,int topic,Guid request,Guid lease,bool noEffect=false)
        {
            try{Stop(actor,topic,request,lease,noEffect);}catch(SqlException){/* exact persisted stage remains fenced */}
            try{return Receipt(actor,topic,request);}catch(SqlException){return Result(topic,request,TopicPdfState.Hold);}
        }

        private Row Claim(int actor,int topic,Guid request,Guid lease,bool reconcile)
        {
            return Tx((c,tx)=>{
                var current=Current(c,tx,actor,topic);if(current==null)return null;
                var r=Find(c,tx,actor,topic,request);if(!SameScope(current,r))return null;
                var utc=Utc(c,tx);
                if(!current.Exact(r.Prior))
                {
                    if(!reconcile&&r.State==0&&!(r.LeaseUntil>utc))
                    {
                        bool noEffect=r.File==null&&r.Attempts==0;
                        Exec(c,tx,noEffect?
                            @"UPDATE dbo.PracticeTopicPdfIntents SET State=3,CompletedAtUtc=SYSUTCDATETIME(),Payload=NULL,AvailableAtUtc=NULL,LeaseToken=NULL,LeaseUntilUtc=NULL WHERE RequestId=@r AND TopicId=@topic AND ActorId=@actor AND State=0":
                            @"UPDATE dbo.PracticeTopicPdfIntents SET State=2,Indeterminate=CASE WHEN Attempts>0 THEN 1 ELSE Indeterminate END,AvailableAtUtc=NULL,LeaseToken=NULL,LeaseUntilUtc=NULL WHERE RequestId=@r AND TopicId=@topic AND ActorId=@actor AND State=0",
                            GuidArg("@r",request),Int("@topic",topic),Int("@actor",actor));
                    }
                    return null;
                }
                if(reconcile)
                {
                    if(r.State!=2||r.Attempts<=0||r.File==null)return null;
                }
                else
                {
                    if(r.State!=0||r.Available>utc||r.LeaseUntil>utc)return null;
                    if(r.Attempts>0)
                    {
                        Exec(c,tx,@"UPDATE dbo.PracticeTopicPdfIntents SET State=2,Indeterminate=1,AvailableAtUtc=NULL,LeaseToken=NULL,LeaseUntilUtc=NULL
 WHERE RequestId=@r AND TopicId=@topic AND ActorId=@actor AND State=0",GuidArg("@r",request),Int("@topic",topic),Int("@actor",actor));
                        return null;
                    }
                }
                int changed=Exec(c,tx,@"UPDATE dbo.PracticeTopicPdfIntents SET State=0,AvailableAtUtc=@now,LeaseToken=@lease,LeaseUntilUtc=@until
 WHERE RequestId=@r AND TopicId=@topic AND ActorId=@actor AND State=@state",
                    LeaseArgs(actor,topic,request,lease,UtcArg("@now",utc),UtcArg("@until",utc.AddMinutes(1)),Int("@state",r.State)));
                if(changed!=1)return null;
                r.State=0;r.Lease=lease;r.LeaseUntil=utc.AddMinutes(1);r.Prior.SchoolCode=current.SchoolCode;return r;
            });
        }

        // Every short phase re-reads actual teacher/school/subject and the complete
        // prior topic snapshot under lock. Refresh lease only before the next await.
        private TopicPdfSnapshot Step(int actor,int topic,Guid request,Guid lease,Func<SqlConnection,SqlTransaction,Row,DateTime,TopicPdfSnapshot,bool> write=null)
        {
            return Tx((c,tx)=>{
                var current=Current(c,tx,actor,topic);if(current==null)return null;
                var r=Find(c,tx,actor,topic,request);var utc=Utc(c,tx);
                if(!Leased(r,lease,utc)||!SameScope(current,r)||!current.Exact(r.Prior))return null;
                if(write!=null&&!write(c,tx,r,utc,current))return null;
                if(Exec(c,tx,"UPDATE dbo.PracticeTopicPdfIntents SET LeaseUntilUtc=@until"+LiveLeaseWhere,
                    LeaseArgs(actor,topic,request,lease,UtcArg("@until",utc.AddMinutes(1))))!=1)throw new InvalidOperationException("Topic PDF lease expired.");
                return current;
            });
        }

        private byte[] Payload(int actor,int topic,Guid request,Guid lease)
        {
            using(var c=new SqlConnection(_cs)){c.Open();return Scalar(c,null,@"SELECT Payload FROM dbo.PracticeTopicPdfIntents
 WHERE RequestId=@r AND TopicId=@topic AND ActorId=@actor AND State=0 AND LeaseToken=@lease AND LeaseUntilUtc>SYSUTCDATETIME()",
                LeaseArgs(actor,topic,request,lease)) as byte[];}
        }
        private static TopicPdfRead Expect(Row r,string schoolCode)=>new TopicPdfRead{
            TopicId=r.Prior.TopicId,SchoolId=r.Prior.SchoolId,Length=r.Length,RequestId=r.Request,
            Id=r.File,FolderId=r.Folder,SchoolCode=schoolCode,Sha256=(byte[])r.Sha.Clone()};

        private bool RecordProof(int actor,int topic,Guid request,Guid lease,TopicPdfFileProof proof,string schoolCode)
        {
            var current=Step(actor,topic,request,lease,(c,tx,r,utc,snapshot)=>{
                if(snapshot.SchoolCode!=schoolCode||r.Attempts<=0||!TopicPdfPolicy.File(proof,request,topic,r.Prior.SchoolId,r.File,r.Folder,r.Length,r.Sha))return false;
                return Exec(c,tx,@"UPDATE dbo.PracticeTopicPdfIntents SET ObservedAtUtc=@now,VerifiedAtUtc=@now,
 VerifiedFileId=AllocatedFileId,VerifiedFolderId=FolderId,VerifiedSha256=PayloadSha256,VerifiedLength=PayloadLength,VerifiedOwnerOnly=1,
 VerifiedRequestId=RequestId,VerifiedTopicId=TopicId,VerifiedSchoolId=SchoolId,VerifiedMimeType='application/pdf',VerifiedMarkerRole='topic-instruction-pdf'"+LiveLeaseWhere,
                    LeaseArgs(actor,topic,request,lease,UtcArg("@now",utc)))==1;
            });
            return current!=null&&current.SchoolCode==schoolCode;
        }
        private TopicPdfReceipt Apply(int actor,int topic,Guid request,Guid lease,string schoolCode)
        {
            return Tx((c,tx)=>{
                var current=Current(c,tx,actor,topic);if(current==null)return Result(topic,request,TopicPdfState.Denied);
                var r=Find(c,tx,actor,topic,request);var utc=Utc(c,tx);
                if(!Leased(r,lease,utc)||!SameScope(current,r)||!current.Exact(r.Prior)||r.Verified==null||current.SchoolCode!=schoolCode)
                    return Result(topic,request,TopicPdfState.Hold);
                var version=Scalar(c,tx,@"UPDATE dbo.PracticeTopics SET Grade=@grade,Title=@title,DefaultDurationMinutes=@duration,
 InstructionsHtml=@html,InstructionFileId=@file,InstructionFileName=@name OUTPUT inserted.AuthoringVersion
 WHERE Id=@topic AND AuthoringVersion=@prior",
                    Int("@grade",r.Grade),Text("@title",r.Title,300),Int("@duration",r.Duration),Text("@html",r.Html),Id("@file",r.File),
                    Text("@name",r.Name,200),Int("@topic",topic),Bin("@prior",r.Prior.Version,8)) as byte[];
                if(version==null||TopicPdfPolicy.BytesEqual(version,r.Prior.Version))throw new InvalidOperationException("Topic PDF pointer CAS failed.");
                var now=Utc(c,tx);
                if(r.LeaseUntil<=now||Exec(c,tx,@"UPDATE dbo.PracticeTopicPdfIntents SET State=1,AppliedAtUtc=@now,CompletedAtUtc=@now,
 AppliedVersion=@version,Payload=NULL,AvailableAtUtc=NULL,LeaseToken=NULL,LeaseUntilUtc=NULL"+LiveLeaseWhere,
                    LeaseArgs(actor,topic,request,lease,UtcArg("@now",now),Bin("@version",version,8)))!=1)
                    throw new InvalidOperationException("Topic PDF receipt CAS failed.");
                return Result(topic,request,TopicPdfState.Applied,version);
            });
        }

        internal async Task<TopicPdfReceipt> ProcessExactAsync(int actor,int topic,Guid request)
        {
            Guid lease=Guid.NewGuid();
            try
            {
                var r=Claim(actor,topic,request,lease,false);
                if(r==null)return Receipt(actor,topic,request);
                var current=Step(actor,topic,request,lease);
                if(current==null)return SafeStop(actor,topic,request,lease,true);
                var folder=await _staging.FindExistingFolderAsync(current.SchoolId,current.SchoolCode).ConfigureAwait(false);
                if(!TopicPdfPolicy.Folder(folder,current))return SafeStop(actor,topic,request,lease,r.File==null);
                if(r.File==null)
                {
                    if(Step(actor,topic,request,lease)==null)return SafeStop(actor,topic,request,lease,true);
                    string id=await _staging.AllocateIdAsync().ConfigureAwait(false);
                    if(!TopicPdfPolicy.DriveId(id)||id==r.Prior.InstructionId||id==r.Prior.TemplateId)return SafeStop(actor,topic,request,lease,true);
                    current=Step(actor,topic,request,lease,(c,tx,row,utc,snapshot)=>snapshot.SchoolCode==folder.SchoolCode&&row.File==null&&row.Attempts==0&&
                        Exec(c,tx,"UPDATE dbo.PracticeTopicPdfIntents SET FolderId=@folder,AllocatedFileId=@file"+LiveLeaseWhere,
                            LeaseArgs(actor,topic,request,lease,Id("@folder",folder.Id),Id("@file",id)))==1);
                    if(current==null||current.SchoolCode!=folder.SchoolCode)return SafeStop(actor,topic,request,lease,true);
                    r.File=id;r.Folder=folder.Id;
                }
                if(folder.Id!=r.Folder)return SafeStop(actor,topic,request,lease);
                var bytes=Payload(actor,topic,request,lease);
                if(bytes==null||bytes.Length!=r.Length||!TopicPdfPolicy.BytesEqual(TopicPdfPolicy.Digest(bytes),r.Sha))return SafeStop(actor,topic,request,lease);
                current=Step(actor,topic,request,lease);
                if(current==null)return SafeStop(actor,topic,request,lease);
                folder=await _staging.FindExistingFolderAsync(current.SchoolId,current.SchoolCode).ConfigureAwait(false);
                if(!TopicPdfPolicy.Folder(folder,current)||folder.Id!=r.Folder)return SafeStop(actor,topic,request,lease);
                current=Step(actor,topic,request,lease,(c,tx,row,utc,snapshot)=>snapshot.SchoolCode==folder.SchoolCode&&row.Attempts==0&&row.File==r.File&&row.Folder==r.Folder&&
                    Exec(c,tx,"UPDATE dbo.PracticeTopicPdfIntents SET Attempts=1,AttemptStartedAtUtc=@now"+LiveLeaseWhere,
                        LeaseArgs(actor,topic,request,lease,UtcArg("@now",utc)))==1);
                if(current==null||current.SchoolCode!=folder.SchoolCode)return SafeStop(actor,topic,request,lease);
                // The durable dispatch above committed before this call. Ambiguous or
                // failed create is never repeated, including retry after a stale lease.
                await _staging.CreateIfAbsentAsync(new TopicPdfCreate{RequestId=request,TopicId=topic,SchoolId=r.Prior.SchoolId,
                    Id=r.File,FolderId=r.Folder,SchoolCode=folder.SchoolCode,Name="[p"+topic+"] "+Path.GetFileNameWithoutExtension(r.Name)+".pdf",Bytes=bytes,Sha256=(byte[])r.Sha.Clone()}).ConfigureAwait(false);
                if(Step(actor,topic,request,lease)==null)return SafeStop(actor,topic,request,lease);
                var proof=await _staging.ReadExactAsync(Expect(r,folder.SchoolCode)).ConfigureAwait(false);
                if(!RecordProof(actor,topic,request,lease,proof,folder.SchoolCode))return SafeStop(actor,topic,request,lease);
                var applied=Apply(actor,topic,request,lease,folder.SchoolCode);
                return applied.State==TopicPdfState.Applied?applied:SafeStop(actor,topic,request,lease);
            }
            catch(Exception)
            { return SafeStop(actor,topic,request,lease); }
        }

        // Explicit positive read-only reconciliation. HOLD is not a normal claimable
        // state. No negative lookup re-arms it; no create is reachable here.
        internal async Task<TopicPdfReceipt> ReconcileExactAsync(int actor,int topic,Guid request)
        {
            Guid lease=Guid.NewGuid();
            try
            {
                var r=Tx((c,tx)=>{
                    var captured=Current(c,tx,actor,topic);if(captured==null)return null;
                    var row=Find(c,tx,actor,topic,request);
                    if(!SameScope(captured,row)||row.State!=2||row.Attempts<=0||!captured.Exact(row.Prior))return null;
                    row.Prior.SchoolCode=captured.SchoolCode;return row;
                });
                if(r==null)return Receipt(actor,topic,request);
                var folder=await _staging.FindExistingFolderAsync(r.Prior.SchoolId,r.Prior.SchoolCode).ConfigureAwait(false);
                if(!TopicPdfPolicy.Folder(folder,r.Prior)||folder.Id!=r.Folder)return Receipt(actor,topic,request);
                var proof=await _staging.ReadExactAsync(Expect(r,folder.SchoolCode)).ConfigureAwait(false);
                if(!TopicPdfPolicy.File(proof,request,topic,r.Prior.SchoolId,r.File,r.Folder,r.Length,r.Sha))return Receipt(actor,topic,request);
                r=Claim(actor,topic,request,lease,true);
                if(r==null)return Receipt(actor,topic,request);
                var current=Step(actor,topic,request,lease);
                if(current==null)return SafeStop(actor,topic,request,lease);
                folder=await _staging.FindExistingFolderAsync(current.SchoolId,current.SchoolCode).ConfigureAwait(false);
                if(!TopicPdfPolicy.Folder(folder,current)||folder.Id!=r.Folder)return SafeStop(actor,topic,request,lease);
                if(Step(actor,topic,request,lease)==null)return SafeStop(actor,topic,request,lease);
                proof=await _staging.ReadExactAsync(Expect(r,folder.SchoolCode)).ConfigureAwait(false);
                if(!RecordProof(actor,topic,request,lease,proof,folder.SchoolCode))return SafeStop(actor,topic,request,lease);
                var applied=Apply(actor,topic,request,lease,folder.SchoolCode);
                return applied.State==TopicPdfState.Applied?applied:SafeStop(actor,topic,request,lease);
            }
            catch(Exception)
            { return SafeStop(actor,topic,request,lease); }
        }
    }
}
