using System;
using System.Data;
using System.Data.Entity;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;

namespace itexam_v2.Services.Practices
{
    // INTERNAL context only. Future UI must receive an authenticated opaque
    // actor/target/version token, not these prior values or a public raw digest.
    internal sealed class PracticeGradeContext
    {
        internal PracticeGradeSnapshot Snapshot { get; }
        internal int ActorId { get; }
        internal int? ActorSchool { get; }
        internal int? ActorClass { get; }
        internal PracticeGradeContext(PracticeGradeSnapshot snapshot, int actorId, int? school, int? actorClass)
        { Snapshot=snapshot;ActorId=actorId;ActorSchool=school;ActorClass=actorClass; }
        internal bool MatchesActor(UserSessionModel actor) => actor != null && actor.Role==UserRole.Teacher &&
            actor.UserId==ActorId && actor.SchoolId==ActorSchool && actor.ClassId==ActorClass;
    }

    internal enum PracticeGradeReceiptStatus { Rejected, Pending, Hold, Applied }

    internal sealed class PracticeGradeReceipt
    {
        internal PracticeGradeReceiptStatus Status { get; set; }
        internal bool IsSuccess => Status==PracticeGradeReceiptStatus.Applied;
        internal bool DefinitiveNoIntent { get; set; }
        internal bool ReloadRequired { get; set; }
        internal Guid RequestId { get; set; }
        internal int PracticeId { get; set; }
        // Canonical decimal strings: do not round a SQL bigint through JS Number.
        internal string ExpectedGradeRevision { get; set; }
        internal string AppliedGradeRevision { get; set; }
        internal decimal? Score { get; set; }
        internal string Feedback { get; set; }
        internal DateTime? AppliedAtUtc { get; set; }
        internal bool Indeterminate { get; set; }
        internal string Message { get; set; }
    }

    // Schema50's trusted constraints still prohibit Grade and nonzero revisions.
    // Runtime routes/worker additionally require the separately reviewed Active marker
    // and exact operation shape; internal fixture calls test the primitive on its
    // disposable catalog only. Old Pause/Submit consumers remain mode-specific.
    internal static class PracticeGradeIntent
    {
        private const byte GradeOperation=3;
        private const byte Pending=0,Applied=1,Hold=2,Rejected=3;
        private const string ScopeHold="scope-hold",WriterHold="writer-hold",UncertainHold="grade-indeterminate";

        internal sealed class Intent : PracticeClosureSnapshot
        {
            public Guid RequestId { get; set; }
            public int ActorId { get; set; }
            public int ActorRole { get; set; }
            public int? ActorSchoolId { get; set; }
            public int? ActorClassId { get; set; }
            public byte Operation { get; set; }
            public byte State { get; set; }
            public bool RequiresRemote { get; set; }
            public long? ExpectedGradeRevision { get; set; }
            public long? AppliedGradeRevision { get; set; }
            public decimal? RequestedScore { get; set; }
            public string RequestedFeedback { get; set; }
            public decimal? ExpectedScore { get; set; }
            public string ExpectedFeedback { get; set; }
            public int? ExpectedGradedByUserId { get; set; }
            public Guid? LeaseToken { get; set; }
            public DateTime? LeaseUntilUtc { get; set; }
            public DateTime? AvailableAtUtc { get; set; }
            public DateTime? AttemptStartedAtUtc { get; set; }
            public DateTime? ObservedAtUtc { get; set; }
            public DateTime? VerifiedAtUtc { get; set; }
            public DateTime? AppliedAtUtc { get; set; }
            public DateTime? CompletedAtUtc { get; set; }
            public int Attempts { get; set; }
            public bool Indeterminate { get; set; }
            public string ErrorCode { get; set; }
            internal PracticeGradeValue Value => new PracticeGradeValue(RequestedScore,RequestedFeedback);
            internal PracticeGradeSnapshot GradeSnapshot => new PracticeGradeSnapshot(this,ExpectedGradeRevision.Value,
                ExpectedScore,ExpectedFeedback,ExpectedGradedByUserId);
        }

        private static SqlParameter Arg(string name,object value) => new SqlParameter(name,value??DBNull.Value);
        private static SqlParameter GuidArg(string name,Guid? value) => new SqlParameter(name,SqlDbType.UniqueIdentifier){Value=(object)value??DBNull.Value};
        private static SqlParameter Str(string name,string value,int size) => new SqlParameter(name,SqlDbType.NVarChar,size){Value=(object)value??DBNull.Value};
        private static SqlParameter IntArg(string name,int? value) => new SqlParameter(name,SqlDbType.Int){Value=(object)value??DBNull.Value};
        private static SqlParameter LongArg(string name,long? value) => new SqlParameter(name,SqlDbType.BigInt){Value=(object)value??DBNull.Value};
        private static SqlParameter DateArg(string name,DateTime? value) => new SqlParameter(name,SqlDbType.DateTime){Value=(object)value??DBNull.Value};
        private static SqlParameter UtcArg(string name,DateTime? value) => new SqlParameter(name,SqlDbType.DateTime2){Scale=7,Value=(object)value??DBNull.Value};
        private static SqlParameter ScoreArg(string name,decimal? value) => new SqlParameter(name,SqlDbType.Decimal){Precision=4,Scale=2,Value=(object)value??DBNull.Value};
        private static string RevisionText(long? revision) => revision?.ToString(CultureInfo.InvariantCulture);

        // This is not a runtime bypass. The dormant schema is deliberately refused.
        // Dedicated test fixture alone temporarily removes three trusted CHECKs in
        // its disposable private catalog; production rollout requires separate DDL.
        internal static async Task<bool> ActivationAllowedAsync(ItExamDbContext db,CancellationToken stopping=default) =>
            !QaIsolation.Enabled && await db.Database.SqlQuery<int>(@"
SELECT CASE WHEN COL_LENGTH(N'dbo.StudentPractices',N'GradeRevision') IS NOT NULL
 AND COL_LENGTH(N'dbo.PracticeClosureIntents',N'RequiresRemote') IS NOT NULL
 AND NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name IN
    ('CK_ClosureIntent_GradeDormant','CK_StudentPractice_GradeRevisionDormant'))
 AND EXISTS (SELECT 1 FROM sys.check_constraints WHERE name='CK_ClosureIntent_GradePayload' AND is_disabled=0 AND is_not_trusted=0)
 AND EXISTS (SELECT 1 FROM sys.check_constraints WHERE name='CK_ClosureIntent_Outcome' AND is_disabled=0 AND is_not_trusted=0)
 AND EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.PracticeClosureIntents')
     AND name='UX_ClosureIntent_ActivePractice' AND is_unique=1 AND has_filter=1 AND is_disabled=0)
 THEN 1 ELSE 0 END").SingleAsync(stopping)==1;

        private static IQueryable<StudentPractice> Items(ItExamDbContext db) => PracticeClosureIntent.IncludeScope(db.StudentPractices);
        private static Task<long> RevisionAsync(ItExamDbContext db,int id,CancellationToken stopping) =>
            db.Database.SqlQuery<long>("SELECT GradeRevision FROM dbo.StudentPractices WHERE Id=@p0",id).SingleAsync(stopping);

        internal static Task<Intent> ReadAsync(ItExamDbContext db,Guid request,CancellationToken stopping=default) =>
            db.Database.SqlQuery<Intent>("SELECT * FROM dbo.PracticeClosureIntents WHERE RequestId=@id AND Operation=3",GuidArg("@id",request))
                .SingleOrDefaultAsync(stopping);

        private static async Task<bool> AuthorizedAsync(ItExamDbContext db,StudentPractice item,int actorId,
            int? actorSchool,int? actorClass,CancellationToken stopping)
        {
            if(item?.Topic==null || !item.Topic.SchoolId.HasValue || item.Student==null ||
                item.Student.SchoolId!=item.Topic.SchoolId || actorSchool!=item.Topic.SchoolId) return false;
            var actual=await db.Users.AsNoTracking().Where(u=>u.Id==actorId)
                .Select(u=>new {u.Id,u.IsActive,u.Role,u.SchoolId,u.ClassId,u.SubjectId}).SingleOrDefaultAsync(stopping);
            if(actual==null||!actual.IsActive||actual.Role!=UserRole.Teacher||actual.SchoolId!=actorSchool||actual.ClassId!=actorClass)
                return false;
            var teacher=new UserSessionModel{UserId=actual.Id,Role=actual.Role,SchoolId=actual.SchoolId,ClassId=actual.ClassId,SubjectId=actual.SubjectId};
            var access=new AccessScopeService(db);
            return await AccessScopeService.StudentPracticesForStaff(db.StudentPractices.AsNoTracking(),teacher,
                access.GetTeachingSubjectIds(teacher)).AnyAsync(p=>p.Id==item.Id,stopping)
                && await AccessScopeService.CanAccessPracticeClassAsync(access,teacher,item,false,item.Topic.SubjectId);
        }

        internal static async Task<PracticeGradeContext> ReadContextAsync(Func<ItExamDbContext> open,int id,UserSessionModel actor,
            CancellationToken stopping=default)
        {
            if(actor?.Role!=UserRole.Teacher||id<=0)return null;
            using(var db=open())
            {
                if(!await ActivationAllowedAsync(db,stopping))return null;
                using(var tx=db.Database.BeginTransaction(IsolationLevel.Serializable))
                {
                    await PracticeWorkspaceService.LockPracticeForUpdateAsync(db,id);
                    var item=await Items(db).AsNoTracking().SingleOrDefaultAsync(p=>p.Id==id,stopping);
                    if(!await AuthorizedAsync(db,item,actor.UserId,actor.SchoolId,actor.ClassId,stopping))return null;
                    var result=new PracticeGradeContext(PracticeGradeSnapshot.From(item,await RevisionAsync(db,id,stopping)),actor.UserId,actor.SchoolId,actor.ClassId);
                    tx.Commit();return result;
                }
            }
        }

        // Current values and token source are one locked, authorized snapshot.
        // Recover only the original exact Grade actor; other active intents are a generic fence.
        internal static async Task<PracticeGradeAdmission> ReadAdmissionAsync(Func<ItExamDbContext> open,int id,
            UserSessionModel actor,CancellationToken stopping=default)
        {
            if(actor?.Role!=UserRole.Teacher||id<=0)return null;
            using(var db=open())
            using(var tx=db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                if(!await ActivationAllowedAsync(db,stopping))return null;
                await PracticeWorkspaceService.LockPracticeForUpdateAsync(db,id);
                var item=await Items(db).AsNoTracking().SingleOrDefaultAsync(p=>p.Id==id,stopping);
                if(!await AuthorizedAsync(db,item,actor.UserId,actor.SchoolId,actor.ClassId,stopping))return null;
                var result=new PracticeGradeAdmission{Current=new PracticeGradeContext(
                    PracticeGradeSnapshot.From(item,await RevisionAsync(db,id,stopping)),actor.UserId,actor.SchoolId,actor.ClassId)};
                var row=await db.Database.SqlQuery<Intent>(@"SELECT * FROM dbo.PracticeClosureIntents WITH (UPDLOCK)
WHERE PracticeId=@p0 AND Operation=3 AND CompletedAtUtc IS NULL",id).SingleOrDefaultAsync(stopping);
                if(row!=null&&row.ExpectedGradeRevision.HasValue&&row.ActorRole==(int)UserRole.Teacher&&
                    row.ActorId==actor.UserId&&row.ActorSchoolId==actor.SchoolId&&row.ActorClassId==actor.ClassId&&
                    SameTargetScope(row,item))
                {
                    result.Recovery=new PracticeGradeContext(row.GradeSnapshot,row.ActorId,row.ActorSchoolId,row.ActorClassId);
                    result.Receipt=Response(row);result.Requested=row.Value;
                }
                else result.OtherActive=await PracticeClosureIntent.HasActiveAsync(db,id,stopping);
                result.IssuedAtUtc=DateTime.SpecifyKind(await db.Database.SqlQuery<DateTime>("SELECT SYSUTCDATETIME()").SingleAsync(stopping),DateTimeKind.Utc);
                tx.Commit();return result;
            }
        }

        // Read-only, scope and nonce-bound. No rearm or Drive on status.
        // No receipt after expiry may also mean aged-out completed receipt; never claim
        // the historical request did not apply. The client must reload current values.
        internal static async Task<PracticeGradeReceipt> ReadReceiptAsync(Func<ItExamDbContext> open,PracticeGradeTicket ticket,
            UserSessionModel actor,CancellationToken stopping=default)
        {
            var expected=ticket?.Context;
            if(expected?.Snapshot?.Closure==null||!expected.MatchesActor(actor))return null;
            using(var db=open())
            using(var tx=db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                if(!await ActivationAllowedAsync(db,stopping))return null;
                int id=expected.Snapshot.Closure.PracticeId;
                // UPDLOCK serializes with acceptance before classifying missing/expired.
                await PracticeWorkspaceService.LockPracticeForUpdateAsync(db,id);
                var item=await Items(db).AsNoTracking().SingleOrDefaultAsync(p=>p.Id==id,stopping);
                if(!await AuthorizedAsync(db,item,actor.UserId,actor.SchoolId,actor.ClassId,stopping))return null;
                var row=await ReadAsync(db,ticket.Nonce,stopping);
                if(row!=null)
                {
                    if(!row.ExpectedGradeRevision.HasValue||row.ActorRole!=(int)UserRole.Teacher||
                        row.ActorId!=actor.UserId||row.ActorSchoolId!=actor.SchoolId||row.ActorClassId!=actor.ClassId||
                        !row.GradeSnapshot.SameAs(expected.Snapshot)||!SameTargetScope(row,item))return null;
                    var result=Response(row);tx.Commit();return result;
                }
                if(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.PracticeClosureIntents WHERE RequestId=@id",
                    GuidArg("@id",ticket.Nonce)).SingleAsync(stopping)!=0)return null;
                var utc=await db.Database.SqlQuery<DateTime>("SELECT SYSUTCDATETIME()").SingleAsync(stopping);
                bool expired=!ticket.Admission||utc>=ticket.ExpiresAtUtc;
                var missing=Reply(ticket.Nonce,expected,expired?PracticeGradeReceiptStatus.Rejected:PracticeGradeReceiptStatus.Pending,
                    expired?"Yêu cầu không còn biên nhận. Hãy tải lại điểm hiện tại.":PracticeGradePolicy.PendingMessage);
                // This is a safe instruction to reload, not a statement about old history.
                missing.ReloadRequired=expired;
                tx.Commit();return missing;
            }
        }

        private static bool SameTargetScope(Intent row,StudentPractice item) =>
            item!=null && item.Id==row.PracticeId && item.StudentId==row.StudentId && item.TopicId==row.TopicId &&
            item.Topic?.SchoolId==row.SchoolId && item.Topic.SubjectId==row.SubjectId && item.ClassId==row.ClassId &&
            row.AppType==(int)item.AppType && row.StorageVersion==item.StorageVersion &&
            string.Equals(item.CloudFileId,row.CloudFileId,StringComparison.Ordinal) &&
            string.Equals(item.DrawingFileId,row.DrawingFileId,StringComparison.Ordinal) &&
            string.Equals(item.PermissionId,row.PermissionId,StringComparison.Ordinal);

        private static bool SameRequest(Intent row,PracticeGradeContext expected,PracticeGradeValue value,StudentPractice current) =>
            row.Operation==GradeOperation && row.ExpectedGradeRevision.HasValue && row.ActorRole==(int)UserRole.Teacher &&
            row.ActorId==expected.ActorId && row.ActorSchoolId==expected.ActorSchool && row.ActorClassId==expected.ActorClass &&
            SameTargetScope(row,current) && row.GradeSnapshot.SameAs(expected.Snapshot) && row.Value.SameAs(value);

        // Receipt payload is immutable after acceptance. Never apply a claimed
        // grade against a receipt whose exact requested/prior values were changed
        // out of band while the lease was in flight.
        private static bool SameImmutable(Intent claimed,Intent persisted) =>
            persisted!=null && claimed.RequestId==persisted.RequestId && persisted.Operation==GradeOperation &&
            claimed.RequiresRemote==persisted.RequiresRemote && claimed.ActorId==persisted.ActorId &&
            claimed.ActorRole==persisted.ActorRole && claimed.ActorSchoolId==persisted.ActorSchoolId &&
            claimed.ActorClassId==persisted.ActorClassId && persisted.ExpectedGradeRevision.HasValue &&
            claimed.GradeSnapshot.SameAs(persisted.GradeSnapshot) && claimed.Value.SameAs(persisted.Value);

        private static PracticeGradeReceipt Response(Intent row) => new PracticeGradeReceipt {
            RequestId=row.RequestId,PracticeId=row.PracticeId,ExpectedGradeRevision=RevisionText(row.ExpectedGradeRevision),
            AppliedGradeRevision=row.State==Applied?RevisionText(row.AppliedGradeRevision):null,
            Score=row.State==Applied?row.RequestedScore:null,Feedback=row.State==Applied?row.RequestedFeedback:null,
            AppliedAtUtc=row.State==Applied&&row.AppliedAtUtc.HasValue?(DateTime?)DateTime.SpecifyKind(row.AppliedAtUtc.Value,DateTimeKind.Utc):null,
            Indeterminate=row.Indeterminate,Status=row.State==Applied?PracticeGradeReceiptStatus.Applied:
                row.State==Hold?PracticeGradeReceiptStatus.Hold:row.State==Rejected?PracticeGradeReceiptStatus.Rejected:PracticeGradeReceiptStatus.Pending,
            Message=row.State==Applied?"Đã lưu điểm và lời nhận xét bài thực hành.":row.State==Hold?
                PracticeClosurePolicy.HoldMessage:row.State==Rejected?PracticeGradePolicy.StaleMessage:PracticeGradePolicy.PendingMessage
        };

        private static PracticeGradeReceipt Reply(Guid nonce,PracticeGradeContext context,PracticeGradeReceiptStatus status,
            string message,bool definitive=false) => new PracticeGradeReceipt {
            RequestId=nonce,PracticeId=context?.Snapshot?.Closure?.PracticeId??0,ExpectedGradeRevision=RevisionText(context?.Snapshot?.Revision),
            Status=status,Message=message,DefinitiveNoIntent=definitive
        };

        private static async Task<bool> AnyWriterAsync(ItExamDbContext db,int practice,CancellationToken stopping) =>
            await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeWriterIntents
WHERE TargetKind=1 AND TargetId=@p0 AND CompletedAtUtc IS NULL",practice).SingleAsync(stopping)!=0;

        private static async Task<bool> UnresolvedWriterAsync(ItExamDbContext db,Intent row,CancellationToken stopping) =>
            await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeWriterIntents
WHERE TargetKind=1 AND TargetId=@target AND CompletedAtUtc IS NULL
AND (ObservedAtUtc IS NULL OR RecoveryUncertain=1 OR RecoveryLeaseToken IS NOT NULL OR StudentId<>@student OR SchoolId<>@school
OR ObservedFileId IS NULL OR @file IS NULL OR ObservedFileId COLLATE Latin1_General_100_BIN2<>@file COLLATE Latin1_General_100_BIN2)",
                Arg("@target",row.PracticeId),Arg("@student",row.StudentId),Arg("@school",row.SchoolId),Str("@file",row.CloudFileId,128)).SingleAsync(stopping)!=0;

        private static async Task<bool> NoOtherReferenceAsync(ItExamDbContext db,PracticeClosureSnapshot row,CancellationToken stopping)
        {
            string file=row.AppType==(int)WorkspaceAppType.DrawIO?row.DrawingFileId:row.CloudFileId;
            if(string.IsNullOrWhiteSpace(file))return false;
            return !await db.StudentPractices.AsNoTracking().AnyAsync(p=>p.Id!=row.PracticeId&&(p.CloudFileId==file||p.DrawingFileId==file),stopping)
                && !await db.ExamPracticeArtifacts.AsNoTracking().AnyAsync(a=>a.CloudFileId==file||a.DrawingFileId==file,stopping);
        }

        private static async Task<bool> BudgetAsync(ItExamDbContext db,CancellationToken stopping)
        {
            int taken=await db.Database.SqlQuery<int>(@"DECLARE @result int;
EXEC @result=sys.sp_getapplock @Resource='ITExam.PracticeClosure.Budget',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
SELECT @result;").SingleAsync(stopping);
            if(taken<0)return false;
            int active=await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.PracticeClosureIntents WHERE CompletedAtUtc IS NULL OR Indeterminate=1").SingleAsync(stopping);
            int total=await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.PracticeClosureIntents").SingleAsync(stopping);
            return active<PracticeClosureIntent.MaxActive && total<PracticeClosureIntent.MaxRows;
        }

        private static Task<int> InsertAsync(ItExamDbContext db,Guid nonce,PracticeGradeContext expected,PracticeGradeValue value,
            bool remote,DateTime utc,long? appliedRevision,CancellationToken stopping)
        {
            var row=expected.Snapshot.Closure;
            DateTime? applied=remote?(DateTime?)null:utc;
            return db.Database.ExecuteSqlCommandAsync(@"
INSERT dbo.PracticeClosureIntents(RequestId,PracticeId,StudentId,SchoolId,TopicId,SubjectId,ClassId,AppType,StorageVersion,
OpenGeneration,CloudFileId,DrawingFileId,PermissionId,ExpectedEditExpiresAt,ExpectedClosedAt,ExpectedGradedAt,ExpectedStatus,ExpectedAccessMode,
ActorId,ActorRole,ActorSchoolId,ActorClassId,RequestedSubmit,Operation,State,CreatedAtUtc,AvailableAtUtc,AppliedAtUtc,CompletedAtUtc,
RequiresRemote,ExpectedGradeRevision,AppliedGradeRevision,RequestedScore,RequestedFeedback,ExpectedScore,ExpectedFeedback,ExpectedGradedByUserId)
VALUES(@id,@practice,@student,@school,@topic,@subject,@class,@app,@storage,@open,@file,@drawing,@permission,@expiry,@closed,@graded,@status,@access,
@actor,2,@actorSchool,@actorClass,0,3,@state,@created,CASE WHEN @remote=1 THEN SYSUTCDATETIME() ELSE NULL END,@applied,@applied,
@remote,@revision,@newRevision,@score,@feedback,@priorScore,@priorFeedback,@priorTeacher);",stopping,
                GuidArg("@id",nonce),Arg("@practice",row.PracticeId),Arg("@student",row.StudentId),Arg("@school",row.SchoolId),
                Arg("@topic",row.TopicId),Arg("@subject",row.SubjectId),IntArg("@class",row.ClassId),Arg("@app",row.AppType),Arg("@storage",row.StorageVersion),
                GuidArg("@open",row.OpenGeneration),Str("@file",row.CloudFileId,128),Str("@drawing",row.DrawingFileId,128),Str("@permission",row.PermissionId,64),
                DateArg("@expiry",row.ExpectedEditExpiresAt),DateArg("@closed",row.ExpectedClosedAt),DateArg("@graded",row.ExpectedGradedAt),
                Arg("@status",row.ExpectedStatus),Arg("@access",row.ExpectedAccessMode),Arg("@actor",expected.ActorId),
                IntArg("@actorSchool",expected.ActorSchool),IntArg("@actorClass",expected.ActorClass),
                Arg("@state",remote?Pending:Applied),UtcArg("@created",utc),UtcArg("@applied",applied),Arg("@remote",remote),
                LongArg("@revision",expected.Snapshot.Revision),LongArg("@newRevision",appliedRevision),
                ScoreArg("@score",value.Score),Str("@feedback",value.Feedback,1000),ScoreArg("@priorScore",expected.Snapshot.Score),
                Str("@priorFeedback",expected.Snapshot.Feedback,1000),IntArg("@priorTeacher",expected.Snapshot.GradedByUserId));
        }

        private static async Task ApplyAtomicAsync(ItExamDbContext db,StudentPractice item,PracticeGradeValue value,int actorId,
            long revision,long next,DateTime utc,CancellationToken stopping)
        {
            if(db.Database.CurrentTransaction==null)throw new InvalidOperationException(PracticeGradePolicy.ScopeMessage);
            if(await db.Database.ExecuteSqlCommandAsync(
                "UPDATE dbo.StudentPractices SET GradeRevision=@p1 WHERE Id=@p0 AND GradeRevision=@p2",
                stopping,item.Id,next,revision)!=1)throw new InvalidOperationException(PracticeGradePolicy.StaleMessage);
            PracticeGradePolicy.ApplyVerified(item,value,actorId,utc.ToLocalTime());
            await db.SaveChangesAsync(stopping);
        }

        internal static async Task<PracticeGradeReceipt> AcceptAsync(Func<ItExamDbContext> open,PracticeGradeContext expected,Guid nonce,
            string scoreRaw,string feedbackRaw,UserSessionModel actor,CancellationToken stopping=default,
            DateTime? admissionExpiresUtc=null,bool allowNew=true,bool requireRuntimeGate=false,DateTime? admissionIssuedUtc=null)
        {
            bool validValue=PracticeGradePolicy.TryNormalize(scoreRaw,feedbackRaw,out var value,out string validation);
            if(expected?.Snapshot?.Closure==null||nonce==Guid.Empty||!expected.MatchesActor(actor)||
                !PracticeGradePolicy.TryNextRevision(expected.Snapshot.Revision,out long next))
                return Reply(nonce,expected,PracticeGradeReceiptStatus.Rejected,PracticeGradePolicy.ScopeMessage);
            bool uncertain=false;
            try
            {
                using(var db=open())
                {
                    if(!await ActivationAllowedAsync(db,stopping))
                        return Reply(nonce,expected,PracticeGradeReceiptStatus.Rejected,PracticeGradePolicy.ScopeMessage);
                    using(var tx=db.Database.BeginTransaction(IsolationLevel.Serializable))
                    {
                        int id=expected.Snapshot.Closure.PracticeId;
                        await PracticeWorkspaceService.LockPracticeForUpdateAsync(db,id);
                        var current=await Items(db).SingleOrDefaultAsync(p=>p.Id==id,stopping);
                        if(!await AuthorizedAsync(db,current,actor.UserId,actor.SchoolId,actor.ClassId,stopping))
                            return Reply(nonce,expected,PracticeGradeReceiptStatus.Rejected,PracticeGradePolicy.ScopeMessage);
                        if(requireRuntimeGate)
                        {
                            var mode=await PracticeGradeActivation.ModeAsync(db,stopping);
                            if(mode!=GradeAdmissionMode.Enabled&&mode!=GradeAdmissionMode.Paused)
                                return Reply(nonce,expected,PracticeGradeReceiptStatus.Rejected,PracticeGradeTransport.Unavailable);
                            allowNew=allowNew&&mode==GradeAdmissionMode.Enabled;
                        }
                        var existing=await ReadAsync(db,nonce,stopping);
                        if(existing!=null)
                        {
                            if(!validValue||!SameRequest(existing,expected,value,current))
                                return Reply(nonce,expected,PracticeGradeReceiptStatus.Rejected,PracticeGradePolicy.StaleMessage);
                            // Exact historical receipt can be returned but never applied
                            // to a new revision/generation. Pending stale stays fenced.
                            if(!existing.CompletedAtUtc.HasValue && existing.State==Hold && existing.GradeSnapshot.Matches(current,await RevisionAsync(db,id,stopping)) &&
                                !await PracticeClosureIntent.HasConflictingDriveWorkAsync(db,current,stopping) &&
                                !await UnresolvedWriterAsync(db,existing,stopping))
                            {
                                await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeClosureIntents SET State=0,AvailableAtUtc=SYSUTCDATETIME()
WHERE RequestId=@id AND Operation=3 AND State=2 AND CompletedAtUtc IS NULL AND LeaseToken IS NULL;",
                                    stopping,GuidArg("@id",nonce));
                                existing=await ReadAsync(db,nonce,stopping);
                            }
                            tx.Commit();
                            return Response(existing);
                        }
                        if(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.PracticeClosureIntents WHERE RequestId=@id",
                            GuidArg("@id",nonce)).SingleAsync(stopping)!=0)
                            return Reply(nonce,expected,PracticeGradeReceiptStatus.Rejected,PracticeGradePolicy.StaleMessage);

                        if(!validValue)return Reply(nonce,expected,PracticeGradeReceiptStatus.Rejected,validation,true);
                        // Existing exact receipt lookup precedes admission expiry; after
                        // taking the same target lock use SQL UTC, not pre-request app time.
                        bool admissionValid=allowNew;
                        if(admissionValid&&(requireRuntimeGate||admissionIssuedUtc.HasValue||admissionExpiresUtc.HasValue))
                        {
                            var sqlUtc=await db.Database.SqlQuery<DateTime>("SELECT SYSUTCDATETIME()").SingleAsync(stopping);
                            admissionValid=admissionIssuedUtc.HasValue&&admissionExpiresUtc.HasValue&&
                                admissionIssuedUtc.Value.Kind==DateTimeKind.Utc&&admissionExpiresUtc.Value.Kind==DateTimeKind.Utc&&
                                admissionExpiresUtc.Value-admissionIssuedUtc.Value==TimeSpan.FromMinutes(30)&&
                                admissionIssuedUtc.Value<=sqlUtc&&sqlUtc<admissionExpiresUtc.Value;
                        }
                        if(!admissionValid)
                        {
                            var denied=Reply(nonce,expected,PracticeGradeReceiptStatus.Rejected,PracticeGradeTransport.Unavailable);
                            denied.ReloadRequired=true;return denied;
                        }
                        long revision=await RevisionAsync(db,id,stopping);
                        var plan=PracticeGradePolicy.Evaluate(current,true,expected.Snapshot.Matches(current,revision),
                            await PracticeClosureIntent.HasActiveAsync(db,id,stopping),
                            await PracticeClosureIntent.HasConflictingDriveWorkAsync(db,current,stopping),
                            await PracticeClosureIntent.HasPendingDrawingAsync(db,id,stopping),
                            await AnyWriterAsync(db,id,stopping));
                        if(plan.Decision==PracticeGradeDecision.Reject)
                            return Reply(nonce,expected,PracticeGradeReceiptStatus.Rejected,plan.Message,true);
                        bool remote=plan.Decision==PracticeGradeDecision.Queue;
                        if(remote&&!await NoOtherReferenceAsync(db,expected.Snapshot.Closure,stopping))
                            return Reply(nonce,expected,PracticeGradeReceiptStatus.Rejected,PracticeGradePolicy.ScopeMessage,true);
                        if(!await BudgetAsync(db,stopping)||await PracticeClosureIntent.HasActiveAsync(db,id,stopping))
                            return Reply(nonce,expected,PracticeGradeReceiptStatus.Rejected,PracticeGradePolicy.PendingMessage,true);
                        DateTime utc=DateTime.UtcNow;
                        // SQL-only evidence is explicit: no remote timestamp or attempt.
                        // Exact receipt and revision/grade transaction rollback together.
                        uncertain=true;
                        if(!remote)
                            await ApplyAtomicAsync(db,current,value,actor.UserId,revision,next,utc,stopping);
                        if(await InsertAsync(db,nonce,expected,value,remote,utc,remote?(long?)null:next,stopping)!=1)
                            throw new InvalidOperationException(PracticeGradePolicy.ScopeMessage);
                        tx.Commit();
                    }
                }
                using(var db=open())
                {
                    var final=await ReadAsync(db,nonce,stopping);
                    var current=await Items(db).AsNoTracking().SingleOrDefaultAsync(p=>p.Id==expected.Snapshot.Closure.PracticeId,stopping);
                    if(final==null||!SameTargetScope(final,current)||
                        !await AuthorizedAsync(db,current,actor.UserId,actor.SchoolId,actor.ClassId,stopping))
                        return Reply(nonce,expected,PracticeGradeReceiptStatus.Pending,PracticeGradePolicy.PendingMessage);
                    return Response(final);
                }
            }
            catch(Exception ex)
            {
                SafeErrors.Report(ex,"Practice.GradeIntentAccept");
                return Reply(nonce,expected,uncertain?PracticeGradeReceiptStatus.Pending:PracticeGradeReceiptStatus.Rejected,
                    uncertain?PracticeGradePolicy.PendingMessage:PracticeGradePolicy.ScopeMessage);
            }
        }

        private static async Task<bool> RuntimeDrainAllowedAsync(ItExamDbContext db,CancellationToken stopping)
        {
            var mode=await PracticeGradeActivation.ModeAsync(db,stopping);
            return mode==GradeAdmissionMode.Enabled||mode==GradeAdmissionMode.Paused;
        }

        // Existing IIS wake adds only one bounded Grade candidate per pass. The
        // actual claim remains exact nonce+lease CAS, never a remote call in SQL.
        // Admission pause still drains already accepted work, never creates new rows.
        internal static async Task<bool> ProcessNextAsync(Func<ItExamDbContext> open,IPracticeFileStorage storage,CancellationToken stopping)
        {
            if(QaIsolation.Enabled||storage==null)return false;
            stopping.ThrowIfCancellationRequested();
            Guid nonce;
            using(var db=open())
            {
                if(!await RuntimeDrainAllowedAsync(db,stopping))return false;
                using(var tx=db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
                {
                    nonce=await db.Database.SqlQuery<Guid>(@"
SELECT TOP(1) c.RequestId FROM dbo.PracticeClosureIntents c WITH (READPAST,READCOMMITTEDLOCK)
WHERE c.Operation=3 AND c.RequiresRemote=1 AND c.State=0 AND c.CompletedAtUtc IS NULL
AND c.AvailableAtUtc<=SYSUTCDATETIME() AND (c.LeaseUntilUtc IS NULL OR c.LeaseUntilUtc<=SYSUTCDATETIME())
AND NOT EXISTS (SELECT 1 FROM dbo.PracticeDriveJobs j WITH (READCOMMITTEDLOCK)
 WHERE j.TargetId=c.PracticeId AND j.Kind IN (2,3,4,6) AND j.LeaseToken IS NOT NULL AND j.LeaseUntilUtc>SYSUTCDATETIME())
AND NOT EXISTS (SELECT 1 FROM dbo.PracticeWriterIntents w WITH (READCOMMITTEDLOCK)
 WHERE w.TargetKind=1 AND w.TargetId=c.PracticeId AND w.CompletedAtUtc IS NULL AND w.RecoveryLeaseToken IS NOT NULL)
ORDER BY c.AvailableAtUtc,c.CreatedAtUtc,c.RequestId;").SingleOrDefaultAsync(stopping);
                    tx.Commit();
                }
            }
            return nonce!=Guid.Empty&&await ProcessExactAsync(open,storage,nonce,stopping,requireRuntimeGate:true);
        }

        // Completed, determinate owned receipts only. Keep active/HOLD/indeterminate,
        // mismatched legacy target/scope and newer receipts. No reset of GradeRevision,
        // no deletion of owner data or old Pause/Submit rows. Admission tokens expire
        // long before this fixed 30-day receipt retention.
        internal static async Task<int> CollectAsync(Func<ItExamDbContext> open,CancellationToken stopping)
        {
            if(QaIsolation.Enabled)return 0;
            try
            {
                using(var db=open())
                {
                    if(!await RuntimeDrainAllowedAsync(db,stopping))return 0;
                    return await db.Database.ExecuteSqlCommandAsync(@"
DELETE TOP(200) c FROM dbo.PracticeClosureIntents c
WHERE c.Operation=3 AND c.State IN(1,3) AND c.Indeterminate=0
  AND c.CompletedAtUtc<DATEADD(day,-30,SYSUTCDATETIME()) AND c.LeaseToken IS NULL
  AND c.LeaseUntilUtc IS NULL AND c.AvailableAtUtc IS NULL
  AND EXISTS(SELECT 1 FROM dbo.StudentPractices p JOIN dbo.PracticeTopics t ON t.Id=p.TopicId
      JOIN dbo.Users u ON u.Id=p.StudentId
      WHERE p.Id=c.PracticeId AND p.StudentId=c.StudentId AND p.TopicId=c.TopicId
      AND t.SchoolId=c.SchoolId AND t.SubjectId=c.SubjectId AND u.SchoolId=c.SchoolId
      AND (p.ClassId=c.ClassId OR p.ClassId IS NULL AND c.ClassId IS NULL)
      AND p.AppType=c.AppType AND p.StorageVersion=c.StorageVersion
      AND (p.WorkspaceOpenId=c.OpenGeneration OR p.WorkspaceOpenId IS NULL AND c.OpenGeneration IS NULL)
      AND ((CONVERT(nvarchar(max),p.CloudFileId) COLLATE Latin1_General_100_BIN2=CONVERT(nvarchar(max),c.CloudFileId) COLLATE Latin1_General_100_BIN2 AND DATALENGTH(CONVERT(nvarchar(max),p.CloudFileId))=DATALENGTH(CONVERT(nvarchar(max),c.CloudFileId))) OR p.CloudFileId IS NULL AND c.CloudFileId IS NULL)
      AND ((CONVERT(nvarchar(max),p.DrawingFileId) COLLATE Latin1_General_100_BIN2=CONVERT(nvarchar(max),c.DrawingFileId) COLLATE Latin1_General_100_BIN2 AND DATALENGTH(CONVERT(nvarchar(max),p.DrawingFileId))=DATALENGTH(CONVERT(nvarchar(max),c.DrawingFileId))) OR p.DrawingFileId IS NULL AND c.DrawingFileId IS NULL)
      AND ((CONVERT(nvarchar(max),p.PermissionId) COLLATE Latin1_General_100_BIN2=CONVERT(nvarchar(max),c.PermissionId) COLLATE Latin1_General_100_BIN2 AND DATALENGTH(CONVERT(nvarchar(max),p.PermissionId))=DATALENGTH(CONVERT(nvarchar(max),c.PermissionId))) OR p.PermissionId IS NULL AND c.PermissionId IS NULL)
      AND p.GradeRevision>=CASE WHEN c.State=1 THEN c.AppliedGradeRevision ELSE c.ExpectedGradeRevision END);",stopping);
                }
            }
            catch(OperationCanceledException) when(stopping.IsCancellationRequested){throw;}
            catch(Exception ex){SafeErrors.Report(ex,"Practice.GradeCollect");return 0;}
        }

        private static async Task<Intent> ClaimAsync(Func<ItExamDbContext> open,Guid nonce,Guid token,CancellationToken stopping,bool requireRuntimeGate)
        {
            using(var db=open())
            {
                if(!await ActivationAllowedAsync(db,stopping)||requireRuntimeGate&&!await RuntimeDrainAllowedAsync(db,stopping))return null;
                using(var tx=db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
                {
                    var row=await db.Database.SqlQuery<Intent>(@"
;WITH next_grade AS (
 SELECT TOP(1) c.* FROM dbo.PracticeClosureIntents c WITH (UPDLOCK,READPAST,READCOMMITTEDLOCK)
 WHERE c.RequestId=@id AND c.Operation=3 AND c.RequiresRemote=1 AND c.State=0 AND c.CompletedAtUtc IS NULL
 AND c.AvailableAtUtc<=SYSUTCDATETIME() AND (c.LeaseUntilUtc IS NULL OR c.LeaseUntilUtc<=SYSUTCDATETIME())
 AND NOT EXISTS (SELECT 1 FROM dbo.PracticeDriveJobs j WITH (READCOMMITTEDLOCK)
 WHERE j.TargetId=c.PracticeId AND j.Kind IN (2,3,4,6) AND j.LeaseToken IS NOT NULL AND j.LeaseUntilUtc>SYSUTCDATETIME())
 AND NOT EXISTS (SELECT 1 FROM dbo.PracticeWriterIntents w WITH (READCOMMITTEDLOCK)
 WHERE w.TargetKind=1 AND w.TargetId=c.PracticeId AND w.CompletedAtUtc IS NULL AND w.RecoveryLeaseToken IS NOT NULL)
)
UPDATE next_grade SET Indeterminate=CASE WHEN LeaseToken IS NOT NULL AND AttemptStartedAtUtc IS NOT NULL AND ObservedAtUtc IS NULL THEN 1 ELSE Indeterminate END,
LeaseToken=@token,LeaseUntilUtc=DATEADD(second,@seconds,SYSUTCDATETIME()),
Attempts=CASE WHEN Attempts<10000 THEN Attempts+1 ELSE Attempts END OUTPUT inserted.*;",
                        GuidArg("@id",nonce),GuidArg("@token",token),Arg("@seconds",PracticeClosureIntent.LeaseSeconds)).SingleOrDefaultAsync(stopping);
                    tx.Commit();return row;
                }
            }
        }

        private static async Task<bool> RenewAsync(Func<ItExamDbContext> open,Guid nonce,Guid token,CancellationToken stopping,bool requireRuntimeGate)
        {
            using(var db=open())
            {
                if(requireRuntimeGate&&!await RuntimeDrainAllowedAsync(db,stopping))return false;
                return await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeClosureIntents
SET LeaseUntilUtc=DATEADD(second,@seconds,SYSUTCDATETIME())
WHERE RequestId=@id AND Operation=3 AND State=0 AND CompletedAtUtc IS NULL AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();",
                    stopping,Arg("@seconds",PracticeClosureIntent.LeaseSeconds),GuidArg("@id",nonce),GuidArg("@token",token))==1;
            }
        }

        private static async Task HeartbeatAsync(Func<ItExamDbContext> open,Guid nonce,Guid token,CancellationToken timer,CancellationTokenSource operation,bool requireRuntimeGate)
        {
            try
            {
                while(!timer.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(PracticeClosureIntent.LeaseSeconds/4),timer);
                    if(!await RenewAsync(open,nonce,token,timer,requireRuntimeGate)){operation.Cancel();return;}
                }
            }
            catch(OperationCanceledException) when(timer.IsCancellationRequested){}
            catch{operation.Cancel();}
        }

        private static async Task<bool> ExactCurrentAsync(ItExamDbContext db,Intent row,StudentPractice current,CancellationToken stopping) =>
            current!=null && row.GradeSnapshot.Matches(current,await RevisionAsync(db,row.PracticeId,stopping)) &&
            await NoOtherReferenceAsync(db,row,stopping);

        private static async Task<bool> CanPublishAsync(Func<ItExamDbContext> open,Intent row,Guid token,CancellationToken stopping,bool requireRuntimeGate)
        {
            using(var db=open())
            {
                if(requireRuntimeGate&&!await RuntimeDrainAllowedAsync(db,stopping))return false;
                if(await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeClosureIntents
WHERE RequestId=@id AND Operation=3 AND State=0 AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();",
                    GuidArg("@id",row.RequestId),GuidArg("@token",token)).SingleAsync(stopping)!=1)return false;
                if(!SameImmutable(row,await ReadAsync(db,row.RequestId,stopping)))return false;
                var current=await Items(db).AsNoTracking().SingleOrDefaultAsync(p=>p.Id==row.PracticeId,stopping);
                return await ExactCurrentAsync(db,row,current,stopping) &&
                    await AuthorizedAsync(db,current,row.ActorId,row.ActorSchoolId,row.ActorClassId,stopping) &&
                    !await UnresolvedWriterAsync(db,row,stopping);
            }
        }

        // Single exact request. The IIS lane must pass requireRuntimeGate=true;
        // fixture-only explicit invocation can rehearse the separate SQL primitive.
        internal static async Task<bool> ProcessExactAsync(Func<ItExamDbContext> open,IPracticeFileStorage storage,Guid nonce,CancellationToken stopping,
            bool requireRuntimeGate=false)
        {
            if(QaIsolation.Enabled||storage==null||nonce==Guid.Empty)return false;
            stopping.ThrowIfCancellationRequested();
            Guid token=Guid.NewGuid(); var row=await ClaimAsync(open,nonce,token,stopping,requireRuntimeGate);
            if(row==null)return false;
            bool started=false,observed=false,verified=false,unknownWriter=false,actor=false;
            string error=null;
            using(var operation=CancellationTokenSource.CreateLinkedTokenSource(stopping))
            using(var renewing=CancellationTokenSource.CreateLinkedTokenSource(stopping))
            using(var fence=new DriveMutationLease(ct=>RenewAsync(open,nonce,token,ct,requireRuntimeGate),operation.Token))
            {
                Task heartbeat=HeartbeatAsync(open,nonce,token,renewing.Token,operation,requireRuntimeGate);
                try
                {
                    using(var db=open())
                    {
                        if(requireRuntimeGate&&!await RuntimeDrainAllowedAsync(db,operation.Token))throw new DriveMutationLeaseLostException();
                        var current=await Items(db).AsNoTracking().SingleOrDefaultAsync(p=>p.Id==row.PracticeId,operation.Token);
                        if(!SameImmutable(row,await ReadAsync(db,row.RequestId,operation.Token))||
                            !await ExactCurrentAsync(db,row,current,operation.Token))error=ScopeHold;
                        else
                        {
                            actor=await AuthorizedAsync(db,current,row.ActorId,row.ActorSchoolId,row.ActorClassId,operation.Token);
                            unknownWriter=await UnresolvedWriterAsync(db,row,operation.Token);
                        }
                    }
                    if(error==null)
                    {
                        bool publish=actor&&!unknownWriter;
                        bool contain=!publish&&row.AppType!=(int)WorkspaceAppType.DrawIO;
                        if(publish||contain)
                        {
                            using(var db=open())
                                if(await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeClosureIntents
SET AttemptStartedAtUtc=SYSUTCDATETIME(),ObservedAtUtc=NULL,VerifiedAtUtc=NULL
WHERE RequestId=@id AND Operation=3 AND State=0 AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();",
                                    operation.Token,GuidArg("@id",nonce),GuidArg("@token",token))!=1)throw new DriveMutationLeaseLostException();
                            started=true;await DriveMutationLease.CheckAsync(true,operation.Token);
                            if(publish)
                            {
                                using(var window=new PracticeClosurePublicationWindow(ct=>CanPublishAsync(open,row,token,ct,requireRuntimeGate)))
                                {
                                    // Check even before the provider's first call; provider
                                    // rechecks before every newly public reader attempt.
                                    await PracticeClosurePublicationWindow.CheckAsync(operation.Token);
                                    await storage.SetSubmittedPracticeViewerAsync(row.AppType==(int)WorkspaceAppType.DrawIO?
                                        row.DrawingFileId:row.CloudFileId,row.PermissionId,(WorkspaceAppType)row.AppType,true);
                                }
                                observed=true;verified=true; // Only completed submitted-viewer readback proves Grade publication.
                            }
                            else
                            {
                                var containment=storage as IPracticeWriterRecoveryStorage;
                                if(containment==null)throw new InvalidOperationException(PracticeGradePolicy.ScopeMessage);
                                // Containment never proves the required reader policy. A false/no-change
                                // result is conservatively unobserved here; neither result permits grade.
                                observed=await containment.ContainWriterIntentAsync(null,row.CloudFileId,(WorkspaceAppType)row.AppType,
                                    row.PermissionId,null,false,operation.Token);
                            }
                            await DriveMutationLease.CheckAsync(true,operation.Token);
                        }
                        if(!actor)error=ScopeHold;else if(unknownWriter)error=WriterHold;
                    }
                }
                catch(DriveMutationLeaseLostException){return true;}
                catch(OperationCanceledException) when(stopping.IsCancellationRequested){throw;}
                catch(Exception ex)
                {
                    // A provider can throw after an earlier remote substep. Once started,
                    // no 403/429/validation/transport exception by itself proves whole-operation
                    // completion or no effect. Preserve sticky uncertainty until exact readback.
                    error=PracticeDrawingUploadOutbox.SafeFailureCategory("grade",ex);
                    SafeErrors.Report(ex,"Practice.GradeIntentRemote");
                }
                finally{renewing.Cancel();await heartbeat;}
            }
            await FinishAsync(open,row,token,started,observed,verified,unknownWriter,error,stopping,requireRuntimeGate);
            return true;
        }

        private static async Task FinishAsync(Func<ItExamDbContext> open,Intent row,Guid token,bool started,bool observed,bool verified,
            bool unknownWriter,string error,CancellationToken stopping,bool requireRuntimeGate)
        {
            using(var db=open())
            using(var tx=db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                await PracticeWorkspaceService.LockPracticeForUpdateAsync(db,row.PracticeId);
                if(requireRuntimeGate&&!await RuntimeDrainAllowedAsync(db,stopping))return; // preserve durable lease/evidence for review
                var current=await Items(db).SingleOrDefaultAsync(p=>p.Id==row.PracticeId,stopping);
                if(await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeClosureIntents WITH (UPDLOCK)
WHERE RequestId=@id AND Operation=3 AND State=0 AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();",
                    GuidArg("@id",row.RequestId),GuidArg("@token",token)).SingleAsync(stopping)!=1)return;
                bool exact=SameImmutable(row,await ReadAsync(db,row.RequestId,stopping))&&
                    await ExactCurrentAsync(db,row,current,stopping);
                bool actor=exact&&await AuthorizedAsync(db,current,row.ActorId,row.ActorSchoolId,row.ActorClassId,stopping);
                bool indeterminate=row.Indeterminate||(started&&!observed);
                unknownWriter=unknownWriter||(exact&&await UnresolvedWriterAsync(db,row,stopping));
                bool apply=error==null&&PracticeGradePolicy.CanApply(PracticeGradeDecision.Queue,exact,actor,unknownWriter,verified);
                DateTime utc=DateTime.UtcNow;
                long? revision=null;
                if(apply)
                {
                    if(row.AppType!=(int)WorkspaceAppType.DrawIO)
                        await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeWriterIntents
SET VerifiedAtUtc=SYSUTCDATETIME(),CompletedAtUtc=SYSUTCDATETIME(),AvailableAtUtc=NULL,RearmPending=0
WHERE TargetKind=1 AND TargetId=@p0 AND StudentId=@p1 AND SchoolId=@p2 AND CompletedAtUtc IS NULL
AND ObservedAtUtc IS NOT NULL AND RecoveryUncertain=0 AND RecoveryLeaseToken IS NULL
AND ObservedFileId COLLATE Latin1_General_100_BIN2=@p3 COLLATE Latin1_General_100_BIN2;",
                            stopping,row.PracticeId,row.StudentId,row.SchoolId,row.CloudFileId);
                    if(await UnresolvedWriterAsync(db,row,stopping)){unknownWriter=true;apply=false;}
                }
                if(apply)
                {
                    if(!PracticeGradePolicy.TryNextRevision(row.ExpectedGradeRevision.Value,out long next))
                        throw new InvalidOperationException(PracticeGradePolicy.StaleMessage);
                    await ApplyAtomicAsync(db,current,row.Value,row.ActorId,row.ExpectedGradeRevision.Value,next,utc,stopping);
                    revision=next;
                }
                bool hold=!apply&&(!exact||!actor||unknownWriter||(error!=null&&row.Attempts>=6));
                if(!apply&&error==null)error=!exact||!actor?ScopeHold:unknownWriter?WriterHold:UncertainHold;
                int state=apply?Applied:hold?Hold:Pending;
                if(await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeClosureIntents SET State=@state,Indeterminate=@unknown,
ObservedAtUtc=CASE WHEN @observed=1 THEN SYSUTCDATETIME() ELSE ObservedAtUtc END,
VerifiedAtUtc=CASE WHEN @verified=1 THEN SYSUTCDATETIME() ELSE VerifiedAtUtc END,
AppliedAtUtc=@applied,CompletedAtUtc=CASE WHEN @state=1 THEN SYSUTCDATETIME() ELSE NULL END,AppliedGradeRevision=@revision,
AvailableAtUtc=CASE WHEN @state=0 THEN DATEADD(second,@delay,SYSUTCDATETIME()) ELSE NULL END,
LeaseToken=NULL,LeaseUntilUtc=NULL,ErrorCode=@error
WHERE RequestId=@id AND Operation=3 AND State=0 AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();",
                    stopping,Arg("@state",state),Arg("@unknown",indeterminate),Arg("@observed",observed?1:0),Arg("@verified",verified?1:0),
                    UtcArg("@applied",apply?(DateTime?)utc:null),LongArg("@revision",revision),
                    Arg("@delay",Math.Min(300,5*(1<<Math.Min(6,Math.Max(0,row.Attempts-1))))),Str("@error",apply?null:error,64),
                    GuidArg("@id",row.RequestId),GuidArg("@token",token))!=1)throw new DriveMutationLeaseLostException();
                tx.Commit();
            }
        }
    }
}
