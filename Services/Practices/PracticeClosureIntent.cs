using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Practices;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;

namespace itexam_v2.Services.Practices
{
    // Scope only NEW public-reader creation for an explicit closure. Revoking/downgrading
    // known writers remains safe containment even if actor scope changes during Drive.
    internal sealed class PracticeClosurePublicationWindow : IDisposable
    {
        private static readonly AsyncLocal<PracticeClosurePublicationWindow> Ambient = new AsyncLocal<PracticeClosurePublicationWindow>();
        private readonly PracticeClosurePublicationWindow previous;
        private readonly Func<CancellationToken, Task<bool>> allowed;
        internal PracticeClosurePublicationWindow(Func<CancellationToken, Task<bool>> allowed)
        {
            this.allowed = allowed;
            previous = Ambient.Value;
            Ambient.Value = this;
        }
        internal static async Task CheckAsync(CancellationToken stopping)
        {
            var window = Ambient.Value;
            if (window != null && !await window.allowed(stopping))
                throw new InvalidOperationException(PracticeClosurePolicy.ScopeMessage);
        }
        public void Dispose() { Ambient.Value = previous; }
    }

    // SQL-owned closure outbox. Every accepted close creates an active fence before any
    // Drive call. The target's historical status/score/feedback remain unchanged until
    // scoped effective containment is verified and applied by CAS.
    internal static class PracticeClosureIntent
    {
        internal const int LeaseSeconds = 120, MaxActive = 4096, MaxRows = 20000;
        private const int RetentionDays = 7;
        private const string ScopeHold = "scope-hold", WriterHold = "writer-hold", UncertainHold = "closure-indeterminate";
        private const string SameIdentity = "Mã đóng bài không khớp yêu cầu.";

        internal sealed class Intent : PracticeClosureSnapshot
        {
            public Guid RequestId { get; set; }
            public int ActorId { get; set; }
            public int ActorRole { get; set; }
            public int? ActorSchoolId { get; set; }
            public int? ActorClassId { get; set; }
            public bool RequestedSubmit { get; set; }
            public byte Operation { get; set; }
            public byte State { get; set; }
            public DateTime CreatedAtUtc { get; set; }
            public DateTime? AvailableAtUtc { get; set; }
            public Guid? LeaseToken { get; set; }
            public DateTime? LeaseUntilUtc { get; set; }
            public int Attempts { get; set; }
            public DateTime? AttemptStartedAtUtc { get; set; }
            public DateTime? ObservedAtUtc { get; set; }
            public DateTime? VerifiedAtUtc { get; set; }
            public DateTime? AppliedAtUtc { get; set; }
            public DateTime? CompletedAtUtc { get; set; }
            public bool Indeterminate { get; set; }
            public string ErrorCode { get; set; }
        }

        private static SqlParameter Arg(string name, object value) => new SqlParameter(name, value ?? DBNull.Value);
        private static SqlParameter GuidArg(string name, Guid? value) => new SqlParameter(name, SqlDbType.UniqueIdentifier)
            { Value = (object)value ?? DBNull.Value };
        private static SqlParameter LegacyDate(string name, DateTime? value) => new SqlParameter(name, SqlDbType.DateTime)
            { Value = (object)value ?? DBNull.Value };
        private static SqlParameter StringArg(string name, string value, int size) => new SqlParameter(name, SqlDbType.NVarChar, size)
            { Value = (object)value ?? DBNull.Value };
        private static SqlParameter NullableInt(string name, int? value) => new SqlParameter(name, SqlDbType.Int)
            { Value = (object)value ?? DBNull.Value };

        internal static IQueryable<StudentPractice> IncludeScope(IQueryable<StudentPractice> q) =>
            q.Include(p => p.Topic).Include(p => p.Student.SchoolClass).Include(p => p.SchoolClass);

        private sealed class PendingProjection
        {
            public int PracticeId { get; set; }
            public Guid RequestId { get; set; }
            public Guid? OpenGeneration { get; set; }
            public Guid? CurrentGeneration { get; set; }
            public int ActorId { get; set; }
            public int ActorRole { get; set; }
            public int? ActorSchoolId { get; set; }
            public int? ActorClassId { get; set; }
            public bool RequestedSubmit { get; set; }
            public byte Operation { get; set; }
            public byte State { get; set; }
        }

        internal static async Task<List<PracticeClosureStatusViewModel>> PendingForStudentAsync(ItExamDbContext db, UserSessionModel student)
        {
            if (student?.IsStudent != true) return new List<PracticeClosureStatusViewModel>();
            var rows = await db.Database.SqlQuery<PendingProjection>(@"
SELECT c.PracticeId,c.RequestId,c.OpenGeneration,p.WorkspaceOpenId AS CurrentGeneration,
 c.ActorId,c.ActorRole,c.ActorSchoolId,c.ActorClassId,c.RequestedSubmit,c.Operation,c.State
FROM dbo.PracticeClosureIntents c JOIN dbo.StudentPractices p ON p.Id=c.PracticeId
WHERE c.CompletedAtUtc IS NULL AND c.StudentId=@p0 AND p.StudentId=@p0 AND p.TopicId=c.TopicId;",
                student.UserId).ToListAsync();
            return rows.Select(c =>
            {
                bool canRetry = (c.Operation == 1 || c.Operation == 2) && c.ActorId == student.UserId && c.ActorRole == (int)student.Role &&
                    c.ActorSchoolId == student.SchoolId && c.ActorClassId == student.ClassId && c.OpenGeneration == c.CurrentGeneration;
                return new PracticeClosureStatusViewModel
                {
                    PracticeId = c.PracticeId,
                    RequestId = canRetry ? (Guid?)c.RequestId : null,
                    OpenGeneration = canRetry ? c.OpenGeneration : null,
                    RequestedSubmit = c.RequestedSubmit,
                    IsHold = c.State == (byte)PracticeClosureState.Hold
                };
            }).ToList();
        }

        internal static async Task<bool> HasActiveAsync(ItExamDbContext db, int practiceId, CancellationToken stopping = default) =>
            await db.Database.SqlQuery<int>(
                "SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.PracticeClosureIntents WHERE PracticeId=@p0 AND CompletedAtUtc IS NULL) THEN 1 ELSE 0 END",
                practiceId).SingleAsync(stopping) == 1;

        internal static async Task<bool> HasConflictingDriveWorkAsync(ItExamDbContext db, StudentPractice item,
            CancellationToken stopping = default)
        {
            // Caller holds the practice row lock. Existing live/uncertain queue operations
            // must settle before an explicit close is accepted; do not steal their lease.
            if (await db.Database.SqlQuery<int>(@"
SELECT COUNT(*) FROM dbo.PracticeDriveJobs WITH (UPDLOCK,HOLDLOCK)
WHERE TargetId=@p0 AND Kind IN (2,3,4,6) AND (LeaseToken IS NOT NULL OR
 (Kind IN (2,6) AND AvailableAtUtc IS NOT NULL));", item.Id).SingleAsync(stopping) != 0) return true;
            if (await db.Database.SqlQuery<int>(@"
SELECT COUNT(*) FROM dbo.PracticeWriterIntents WITH (UPDLOCK,HOLDLOCK)
WHERE TargetKind=1 AND TargetId=@p0 AND CompletedAtUtc IS NULL AND RecoveryLeaseToken IS NOT NULL;",
                item.Id).SingleAsync(stopping) != 0) return true;
            // SQL-only preparing cannot acknowledge closure if any old external writer may exist.
            return item.IsPreparingFile && await db.Database.SqlQuery<int>(@"
SELECT COUNT(*) FROM dbo.PracticeWriterIntents
WHERE TargetKind=1 AND TargetId=@p0 AND CompletedAtUtc IS NULL;", item.Id).SingleAsync(stopping) != 0;
        }

        internal static async Task<bool> HasPendingDrawingAsync(ItExamDbContext db, int practiceId, CancellationToken stopping = default) =>
            await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeDrawingUploadIntents
WHERE TargetKind=1 AND TargetId=@p0 AND TerminalState=0;", practiceId).SingleAsync(stopping) != 0;

        internal static async Task<bool> ActorAuthorizedAsync(ItExamDbContext db, StudentPractice item, int actorId,
            int actorRole, int? actorSchool, int? actorClass, CancellationToken stopping = default)
        {
            if (item?.Topic == null || !item.Topic.SchoolId.HasValue) return false;
            var actor = await db.Users.AsNoTracking().Include(u => u.SchoolClass)
                .SingleOrDefaultAsync(u => u.Id == actorId, stopping);
            if (actor == null || !actor.IsActive || (int)actor.Role != actorRole ||
                actor.SchoolId != actorSchool || actor.ClassId != actorClass || actor.SchoolId != item.Topic.SchoolId)
                return false;
            if (actor.Role == UserRole.Student)
                return actor.Id == item.StudentId && actor.ClassId.HasValue && actor.SchoolClass != null &&
                    actor.SchoolClass.SchoolId == item.Topic.SchoolId && actor.SchoolClass.Grade == item.Topic.Grade &&
                    (!item.ClassId.HasValue || item.ClassId == actor.ClassId);
            if (actor.Role != UserRole.Teacher) return false; // existing CloseSession endpoint is student/teacher
            var session = new UserSessionModel { UserId = actor.Id, Role = actor.Role, SchoolId = actor.SchoolId, ClassId = actor.ClassId };
            var access = new AccessScopeService(db);
            return await AccessScopeService.PracticeTopicsForStaff(db.PracticeTopics.AsNoTracking(), session,
                    access.GetTeachingSubjectIds(session)).AnyAsync(t => t.Id == item.TopicId, stopping) &&
                await AccessScopeService.CanAccessPracticeClassAsync(access, session, item, false, item.Topic.SubjectId);
        }

        internal static bool SameRequest(Intent row, StudentPractice item, UserSessionModel actor, bool requestedSubmit, Guid? openGeneration) =>
            row != null && (row.Operation == 1 || row.Operation == 2) && item != null && actor != null && row.PracticeId == item.Id && row.StudentId == item.StudentId &&
            item.TopicId == row.TopicId && item.Topic?.SchoolId == row.SchoolId &&
            item.Topic.SubjectId == row.SubjectId && (int)item.AppType == row.AppType &&
            item.StorageVersion == row.StorageVersion && item.ClassId == row.ClassId &&
            row.ActorId == actor.UserId && row.ActorRole == (int)actor.Role && row.ActorSchoolId == actor.SchoolId &&
            row.ActorClassId == actor.ClassId && row.RequestedSubmit == requestedSubmit && row.OpenGeneration == openGeneration &&
            string.Equals(row.CloudFileId, item.CloudFileId, StringComparison.Ordinal) &&
            string.Equals(row.DrawingFileId, item.DrawingFileId, StringComparison.Ordinal) &&
            string.Equals(row.PermissionId, item.PermissionId, StringComparison.Ordinal);

        internal static Task<Intent> ReadAsync(ItExamDbContext db, Guid requestId, CancellationToken stopping = default) =>
            db.Database.SqlQuery<Intent>("SELECT * FROM dbo.PracticeClosureIntents WHERE RequestId=@id AND Operation IN (1,2)", GuidArg("@id", requestId))
                .SingleOrDefaultAsync(stopping);

        // Reload/legacy clients without their old nonce can join the same exact actor/mode
        // and open generation. They cannot join a different actor's or mode's receipt.
        internal static async Task<Intent> FindExistingAsync(ItExamDbContext db, StudentPractice item,
            UserSessionModel actor, Guid? requestId, bool requestedSubmit, Guid? openGeneration,
            CancellationToken stopping = default)
        {
            var row = requestId.HasValue ? await ReadAsync(db, requestId.Value, stopping) : null;
            if (row != null)
            {
                if (!SameRequest(row, item, actor, requestedSubmit, openGeneration))
                    throw new InvalidOperationException(SameIdentity);
                return row;
            }
            if (requestId.HasValue && await db.Database.SqlQuery<int>(
                "SELECT COUNT(*) FROM dbo.PracticeClosureIntents WHERE RequestId=@id AND Operation NOT IN (1,2)",
                GuidArg("@id",requestId)).SingleAsync(stopping) != 0)
                throw new InvalidOperationException(SameIdentity);
            row = await db.Database.SqlQuery<Intent>(@"
SELECT TOP(1) * FROM dbo.PracticeClosureIntents
WHERE Operation IN (1,2) AND PracticeId=@practice AND ActorId=@actor AND RequestedSubmit=@submit
 AND ((OpenGeneration IS NULL AND @generation IS NULL) OR OpenGeneration=@generation)
ORDER BY CreatedAtUtc DESC,RequestId;",
                Arg("@practice", item.Id), Arg("@actor", actor.UserId), Arg("@submit", requestedSubmit),
                GuidArg("@generation", openGeneration)).SingleOrDefaultAsync(stopping);
            return SameRequest(row, item, actor, requestedSubmit, openGeneration) ? row : null;
        }

        internal static model_Result<bool> Result(Intent receipt)
        {
            if (receipt == null) return model_Result<bool>.Fail(PracticeClosurePolicy.HoldMessage, true);
            if (receipt.Operation != 1 && receipt.Operation != 2) return model_Result<bool>.Fail(PracticeClosurePolicy.ScopeMessage);
            if (receipt.State == (byte)PracticeClosureState.Applied)
                return model_Result<bool>.Success(true, "Đã xác minh khóa tệp và đóng bài thực hành.");
            if (receipt.State == (byte)PracticeClosureState.Rejected)
                return model_Result<bool>.Fail(PracticeClosurePolicy.StaleOpenMessage);
            // Data=true with IsSuccess=false explicitly denotes a durable pending fence,
            // not a successful close/submit. Browser keeps immutable nonce/mode.
            return model_Result<bool>.Fail(receipt.State == (byte)PracticeClosureState.Hold
                ? PracticeClosurePolicy.HoldMessage : PracticeClosurePolicy.PendingMessage, true);
        }

        internal static async Task<bool> EnqueueAsync(ItExamDbContext db, StudentPractice item, UserSessionModel actor,
            Guid requestId, bool requestedSubmit, PracticeClosureOperation operation, CancellationToken stopping = default)
        {
            QaIsolation.ThrowIfEnabled();
            if (db.Database.CurrentTransaction == null || requestId == Guid.Empty || item.TopicId == null || item.Topic?.SchoolId.HasValue != true)
                return false;
            var row = PracticeClosureSnapshot.From(item);
            int locked = await db.Database.SqlQuery<int>(@"
DECLARE @result int;
EXEC @result=sys.sp_getapplock @Resource='ITExam.PracticeClosure.Budget',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
SELECT @result;").SingleAsync(stopping);
            if (locked < 0 || await HasActiveAsync(db, item.Id, stopping)) return false;
            int active = await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.PracticeClosureIntents WHERE CompletedAtUtc IS NULL OR Indeterminate=1")
                .SingleAsync(stopping);
            int total = await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.PracticeClosureIntents").SingleAsync(stopping);
            if (active >= MaxActive || total >= MaxRows) return false;

            int inserted = await db.Database.ExecuteSqlCommandAsync(@"
INSERT dbo.PracticeClosureIntents(RequestId,PracticeId,StudentId,SchoolId,TopicId,SubjectId,ClassId,AppType,StorageVersion,
 OpenGeneration,CloudFileId,DrawingFileId,PermissionId,ExpectedEditExpiresAt,ExpectedClosedAt,ExpectedGradedAt,
 ExpectedStatus,ExpectedAccessMode,ActorId,ActorRole,ActorSchoolId,ActorClassId,RequestedSubmit,Operation,CreatedAtUtc,AvailableAtUtc)
VALUES(@id,@practice,@student,@school,@topic,@subject,@class,@app,@storage,@open,@file,@drawing,@permission,@expiry,@closed,@graded,
 @status,@access,@actor,@role,@actorSchool,@actorClass,@submit,@operation,SYSUTCDATETIME(),SYSUTCDATETIME());",
                stopping, GuidArg("@id", requestId), Arg("@practice", row.PracticeId), Arg("@student", row.StudentId),
                Arg("@school", row.SchoolId), Arg("@topic", row.TopicId), Arg("@subject", row.SubjectId), NullableInt("@class", row.ClassId),
                Arg("@app", row.AppType), Arg("@storage", row.StorageVersion), GuidArg("@open", row.OpenGeneration),
                StringArg("@file", row.CloudFileId, 128), StringArg("@drawing", row.DrawingFileId, 128), StringArg("@permission", row.PermissionId, 64),
                LegacyDate("@expiry", row.ExpectedEditExpiresAt), LegacyDate("@closed", row.ExpectedClosedAt), LegacyDate("@graded", row.ExpectedGradedAt),
                Arg("@status", row.ExpectedStatus), Arg("@access", row.ExpectedAccessMode), Arg("@actor", actor.UserId),
                Arg("@role", (int)actor.Role), NullableInt("@actorSchool", actor.SchoolId), NullableInt("@actorClass", actor.ClassId),
                Arg("@submit", requestedSubmit), Arg("@operation", (byte)operation));
            return inserted == 1;
        }

        internal static async Task RearmHeldAsync(ItExamDbContext db, Intent row, CancellationToken stopping = default)
        {
            if ((row.Operation != 1 && row.Operation != 2) || row.State != (byte)PracticeClosureState.Hold || row.CompletedAtUtc.HasValue ||
                // A previous unclear pause must remain fenced even after a clean proof.
                (row.Indeterminate && row.Operation == (byte)PracticeClosureOperation.Pause)) return;
            if (row.ErrorCode == WriterHold && await HasUnresolvedWriterAsync(db, row, stopping)) return;
            // Caller holds practice lock. Do not start while a recovery lease (even expired)
            // still owns a possibly late ACL operation on the same target.
            if (await db.Database.SqlQuery<int>(@"
SELECT COUNT(*) FROM dbo.PracticeWriterIntents WITH (UPDLOCK,HOLDLOCK)
WHERE TargetKind=1 AND TargetId=@p0 AND CompletedAtUtc IS NULL AND RecoveryLeaseToken IS NOT NULL;",
                row.PracticeId).SingleAsync(stopping) != 0) return;
            await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeClosureIntents SET State=0,AvailableAtUtc=SYSUTCDATETIME()
WHERE RequestId=@id AND Operation IN (1,2) AND State=2 AND CompletedAtUtc IS NULL AND LeaseToken IS NULL;",
                stopping, GuidArg("@id", row.RequestId));
        }

        private static async Task<Intent> ClaimAsync(Func<ItExamDbContext> openDb, Guid? requestId, Guid token, CancellationToken stopping)
        {
            using (var db = openDb())
            using (var tx = db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                var row = await db.Database.SqlQuery<Intent>(@"
;WITH next_close AS (
 SELECT TOP(1) c.* FROM dbo.PracticeClosureIntents c WITH (UPDLOCK,READPAST,READCOMMITTEDLOCK)
 WHERE c.Operation IN (1,2) AND (@id IS NULL OR c.RequestId=@id) AND c.State=0 AND c.CompletedAtUtc IS NULL
 AND c.AvailableAtUtc<=SYSUTCDATETIME() AND (c.LeaseUntilUtc IS NULL OR c.LeaseUntilUtc<=SYSUTCDATETIME())
 AND NOT EXISTS (SELECT 1 FROM dbo.PracticeDriveJobs j WITH (READCOMMITTEDLOCK)
   WHERE j.TargetId=c.PracticeId AND j.Kind IN (2,3,4,6) AND j.LeaseToken IS NOT NULL AND j.LeaseUntilUtc>SYSUTCDATETIME())
 AND NOT EXISTS (SELECT 1 FROM dbo.PracticeWriterIntents w WITH (READCOMMITTEDLOCK)
   WHERE w.TargetKind=1 AND w.TargetId=c.PracticeId AND w.CompletedAtUtc IS NULL AND w.RecoveryLeaseToken IS NOT NULL)
 ORDER BY c.AvailableAtUtc,c.CreatedAtUtc,c.RequestId
)
UPDATE next_close SET Indeterminate=CASE WHEN LeaseToken IS NOT NULL AND AttemptStartedAtUtc IS NOT NULL AND ObservedAtUtc IS NULL THEN 1 ELSE Indeterminate END,
 LeaseToken=@token,LeaseUntilUtc=DATEADD(second,@seconds,SYSUTCDATETIME()),
 Attempts=CASE WHEN Attempts<10000 THEN Attempts+1 ELSE Attempts END
OUTPUT inserted.*;", GuidArg("@id", requestId), GuidArg("@token", token), Arg("@seconds", LeaseSeconds)).SingleOrDefaultAsync(stopping);
                tx.Commit();
                return row;
            }
        }

        private static async Task<bool> RenewAsync(Func<ItExamDbContext> openDb, Guid request, Guid token, CancellationToken stopping)
        {
            using (var db = openDb())
                return await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeClosureIntents SET LeaseUntilUtc=DATEADD(second,@seconds,SYSUTCDATETIME())
WHERE RequestId=@id AND Operation IN (1,2) AND State=0 AND CompletedAtUtc IS NULL AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();",
                    stopping, Arg("@seconds", LeaseSeconds), GuidArg("@id", request), GuidArg("@token", token)) == 1;
        }

        private static async Task HeartbeatAsync(Func<ItExamDbContext> openDb, Guid request, Guid token,
            CancellationToken timer, CancellationTokenSource operation)
        {
            try
            {
                while (!timer.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(LeaseSeconds / 4), timer);
                    if (!await RenewAsync(openDb, request, token, timer)) { operation.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) when (timer.IsCancellationRequested) { }
            catch { operation.Cancel(); }
        }

        private static async Task<bool> HasUnresolvedWriterAsync(ItExamDbContext db, Intent row, CancellationToken stopping)
        {
            // A known observed generation on this SAME exact file may be retired after
            // our fresh closure proof. Unknown/other-file/recovery-indeterminate generations
            // can never be cleared by a point-in-time reader readback.
            return await db.Database.SqlQuery<int>(@"
SELECT COUNT(*) FROM dbo.PracticeWriterIntents
WHERE TargetKind=1 AND TargetId=@target AND CompletedAtUtc IS NULL AND
 (ObservedAtUtc IS NULL OR RecoveryUncertain=1 OR RecoveryLeaseToken IS NOT NULL OR StudentId<>@student OR SchoolId<>@school
  OR ObservedFileId IS NULL OR @file IS NULL OR ObservedFileId COLLATE Latin1_General_100_BIN2<>@file COLLATE Latin1_General_100_BIN2);",
                Arg("@target", row.PracticeId), Arg("@student", row.StudentId), Arg("@school", row.SchoolId),
                StringArg("@file", row.CloudFileId, 128))
                .SingleAsync(stopping) != 0;
        }

        private static async Task<bool> NoOtherReferenceAsync(ItExamDbContext db, Intent row, CancellationToken stopping)
        {
            string file = row.AppType == (int)WorkspaceAppType.DrawIO ? row.DrawingFileId : row.CloudFileId;
            if (string.IsNullOrWhiteSpace(file)) return false;
            return !await db.StudentPractices.AsNoTracking().AnyAsync(p => p.Id != row.PracticeId &&
                (p.CloudFileId == file || p.DrawingFileId == file), stopping) &&
                !await db.ExamPracticeArtifacts.AsNoTracking().AnyAsync(a => a.CloudFileId == file || a.DrawingFileId == file, stopping);
        }

        private static async Task<bool> CanPublishNowAsync(Func<ItExamDbContext> openDb, Intent row, Guid token,
            CancellationToken stopping)
        {
            using (var db = openDb())
            {
                if (await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeClosureIntents
WHERE RequestId=@id AND Operation IN (1,2) AND State=0 AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();",
                    GuidArg("@id", row.RequestId), GuidArg("@token", token)).SingleAsync(stopping) != 1) return false;
                var item = await IncludeScope(db.StudentPractices.AsNoTracking()).SingleOrDefaultAsync(p => p.Id == row.PracticeId, stopping);
                return row.Matches(item) && await NoOtherReferenceAsync(db, row, stopping) &&
                    await ActorAuthorizedAsync(db, item, row.ActorId, row.ActorRole, row.ActorSchoolId, row.ActorClassId, stopping) &&
                    !await HasUnresolvedWriterAsync(db, row, stopping);
            }
        }

        internal static async Task<bool> ProcessNextAsync(Func<ItExamDbContext> openDb, IPracticeFileStorage storage,
            Guid? requestId, CancellationToken stopping)
        {
            if (QaIsolation.Enabled || storage == null) return false;
            stopping.ThrowIfCancellationRequested();
            Guid token = Guid.NewGuid();
            var row = await ClaimAsync(openDb, requestId, token, stopping);
            if (row == null) return false;
            bool started = false, observed = false, verified = false, unresolvedWriter = false, actorAuthorized = false;
            string error = null;
            using (var operation = CancellationTokenSource.CreateLinkedTokenSource(stopping))
            using (var renewing = CancellationTokenSource.CreateLinkedTokenSource(stopping))
            using (var fence = new DriveMutationLease(ct => RenewAsync(openDb, row.RequestId, token, ct), operation.Token))
            {
                Task heartbeat = HeartbeatAsync(openDb, row.RequestId, token, renewing.Token, operation);
                try
                {
                    StudentPractice item;
                    using (var db = openDb())
                    {
                        item = await IncludeScope(db.StudentPractices.AsNoTracking()).SingleOrDefaultAsync(p => p.Id == row.PracticeId, operation.Token);
                        if (!row.Matches(item) || !await NoOtherReferenceAsync(db, row, operation.Token))
                            error = ScopeHold;
                        else
                        {
                            actorAuthorized = await ActorAuthorizedAsync(db, item, row.ActorId, row.ActorRole,
                                row.ActorSchoolId, row.ActorClassId, operation.Token);
                            unresolvedWriter = await HasUnresolvedWriterAsync(db, row, operation.Token);
                        }
                    }
                    if (error == null)
                    {
                        // Before any external mutation, persist that the remote outcome may
                        // become unknown. A crashed/expired claimant leaves durable uncertainty.
                        using (var db = openDb())
                            if (await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeClosureIntents SET AttemptStartedAtUtc=SYSUTCDATETIME(),ObservedAtUtc=NULL
WHERE RequestId=@id AND Operation IN (1,2) AND State=0 AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();",
                                operation.Token, GuidArg("@id", row.RequestId), GuidArg("@token", token)) != 1)
                                throw new DriveMutationLeaseLostException();
                        started = true;
                        await DriveMutationLease.CheckAsync(true, operation.Token);
                        bool publish = row.Operation == (byte)PracticeClosureOperation.Submit && actorAuthorized && !unresolvedWriter;
                        if (publish)
                        {
                            using (var window = new PracticeClosurePublicationWindow(ct => CanPublishNowAsync(openDb, row, token, ct)))
                                await storage.SetSubmittedPracticeViewerAsync(
                                    row.AppType == (int)WorkspaceAppType.DrawIO ? row.DrawingFileId : row.CloudFileId,
                                    row.PermissionId, (WorkspaceAppType)row.AppType, allowPrivateDrawing: true);
                        }
                        else if (row.AppType != (int)WorkspaceAppType.DrawIO)
                        {
                            // Pause and unresolved writer/actor use owner/effective ACL containment,
                            // no new public reader. Production provider must support that proof.
                            var containment = storage as IPracticeWriterRecoveryStorage;
                            if (containment == null) throw new InvalidOperationException("Không xác minh được quyền tệp.");
                            await containment.ContainWriterIntentAsync(null, row.CloudFileId, (WorkspaceAppType)row.AppType,
                                row.PermissionId, null, false, operation.Token);
                        }
                        observed = true;
                        await DriveMutationLease.CheckAsync(true, operation.Token);
                        verified = publish || row.AppType != (int)WorkspaceAppType.DrawIO;
                        if (!actorAuthorized) error = ScopeHold;
                        else if (unresolvedWriter) error = WriterHold;
                    }
                }
                catch (DriveMutationLeaseLostException) { return true; } // successor reclaims sticky evidence
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    // An explicit 403/429 response or invariant rejection completes the HTTP
                    // attempt (may need retry); transport/cancellation/5xx remain indeterminate.
                    bool definitive = DriveBusyException.IsBusy(ex) ||
                        (ex is Google.GoogleApiException api && (int)api.HttpStatusCode < 500) ||
                        ex is InvalidOperationException;
                    observed = observed || definitive;
                    error = PracticeDrawingUploadOutbox.SafeFailureCategory("close", ex);
                    Trace.TraceWarning("Practice closure deferred: {0}", error);
                }
                finally { renewing.Cancel(); await heartbeat; }
            }
            await FinishAsync(openDb, row, token, started, observed, verified, unresolvedWriter, error, stopping);
            return true;
        }

        private static async Task FinishAsync(Func<ItExamDbContext> openDb, Intent row, Guid token, bool started, bool observed,
            bool verified, bool unresolvedWriter, string error, CancellationToken stopping)
        {
            using (var db = openDb())
            using (var tx = db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                await PracticeWorkspaceService.LockPracticeForUpdateAsync(db, row.PracticeId);
                var current = await IncludeScope(db.StudentPractices).SingleOrDefaultAsync(p => p.Id == row.PracticeId, stopping);
                var owner = await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeClosureIntents WITH (UPDLOCK)
WHERE RequestId=@id AND Operation IN (1,2) AND State=0 AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();",
                    GuidArg("@id", row.RequestId), GuidArg("@token", token)).SingleAsync(stopping);
                if (owner != 1) return;

                bool indeterminate = row.Indeterminate || (started && !observed);
                bool exact = row.Matches(current) && await NoOtherReferenceAsync(db, row, stopping);
                bool actor = exact && await ActorAuthorizedAsync(db, current, row.ActorId, row.ActorRole,
                    row.ActorSchoolId, row.ActorClassId, stopping);
                unresolvedWriter = unresolvedWriter || (exact && await HasUnresolvedWriterAsync(db, row, stopping));
                bool apply = exact && actor && error == null &&
                    PracticeClosurePolicy.CanApply(verified, indeterminate, unresolvedWriter, (PracticeClosureOperation)row.Operation);
                DateTime appliedUtc = DateTime.UtcNow;
                if (apply)
                {
                    // Retire only known, observed, exact-file writer generations after this
                    // independently verified same-target closure. Unknown rows never retired.
                    if (row.AppType != (int)WorkspaceAppType.DrawIO)
                        await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeWriterIntents SET VerifiedAtUtc=SYSUTCDATETIME(),CompletedAtUtc=SYSUTCDATETIME(),AvailableAtUtc=NULL,RearmPending=0
WHERE TargetKind=1 AND TargetId=@p0 AND StudentId=@p1 AND SchoolId=@p2 AND CompletedAtUtc IS NULL
AND ObservedAtUtc IS NOT NULL AND RecoveryUncertain=0 AND RecoveryLeaseToken IS NULL
AND ObservedFileId COLLATE Latin1_General_100_BIN2=@p3 COLLATE Latin1_General_100_BIN2;",
                            stopping, row.PracticeId, row.StudentId, row.SchoolId, row.CloudFileId);
                    if (await HasUnresolvedWriterAsync(db, row, stopping)) { unresolvedWriter = true; apply = false; }
                }
                if (apply)
                {
                    PracticeClosurePolicy.Apply(current, (PracticeClosureOperation)row.Operation, appliedUtc.ToLocalTime());
                    await db.SaveChangesAsync(stopping);
                }

                // Definitive scope/identity/unknown writer/uncertain pause => durable HOLD.
                // Quota/transient errors retry with backoff; the active fence never disappears.
                bool hold = !apply && (!exact || !actor || unresolvedWriter ||
                    (verified && indeterminate && row.Operation == (byte)PracticeClosureOperation.Pause) ||
                    (error != null && !error.StartsWith("close-DriveBusy", StringComparison.Ordinal) &&
                     !error.StartsWith("close-GoogleApiException-429", StringComparison.Ordinal) &&
                     row.Attempts >= 6));
                if (!apply && error == null) error = !exact || !actor ? ScopeHold : unresolvedWriter ? WriterHold : UncertainHold;
                int state = apply ? (byte)PracticeClosureState.Applied : hold ? (byte)PracticeClosureState.Hold : (byte)PracticeClosureState.Pending;
                int updated = await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeClosureIntents SET State=@state,Indeterminate=@unknown,
 ObservedAtUtc=CASE WHEN @observed=1 THEN SYSUTCDATETIME() ELSE ObservedAtUtc END,
 VerifiedAtUtc=CASE WHEN @verified=1 THEN SYSUTCDATETIME() ELSE VerifiedAtUtc END,
 AppliedAtUtc=@applied,CompletedAtUtc=CASE WHEN @state=1 THEN SYSUTCDATETIME() ELSE NULL END,
 AvailableAtUtc=CASE WHEN @state=0 THEN DATEADD(second,@delay,SYSUTCDATETIME()) ELSE NULL END,
 LeaseToken=NULL,LeaseUntilUtc=NULL,ErrorCode=@error
WHERE RequestId=@id AND Operation IN (1,2) AND State=0 AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();",
                    stopping, Arg("@state", state), Arg("@unknown", indeterminate), Arg("@observed", observed ? 1 : 0),
                    Arg("@verified", verified ? 1 : 0), new SqlParameter("@applied", SqlDbType.DateTime2)
                    { Scale = 7, Value = apply ? (object)appliedUtc : DBNull.Value },
                    Arg("@delay", Math.Min(300, 5 * (1 << Math.Min(6, Math.Max(0, row.Attempts - 1))))),
                    StringArg("@error", apply ? null : error, 64), GuidArg("@id", row.RequestId), GuidArg("@token", token));
                if (updated != 1) throw new DriveMutationLeaseLostException(); // rollback status/score and writer retirement
                tx.Commit();
            }
        }

        internal static async Task CollectAsync(Func<ItExamDbContext> openDb, CancellationToken stopping)
        {
            if (QaIsolation.Enabled) return;
            using (var db = openDb())
                await db.Database.ExecuteSqlCommandAsync(@"
DELETE TOP(200) FROM dbo.PracticeClosureIntents
WHERE Operation IN (1,2) AND CompletedAtUtc<DATEADD(day,-@p0,SYSUTCDATETIME()) AND State IN(1,3) AND Indeterminate=0 AND LeaseToken IS NULL;",
                    stopping, RetentionDays);
        }
    }
}
