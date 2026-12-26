using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Helpers;
using itexam_v2.Models.Entities;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions.Strategies;
using Newtonsoft.Json;

namespace itexam_v2.Services.Practices
{
    // Separate from IPracticeFileStorage: existing V1/fake implementations remain compatible.
    public interface IPracticeDrawingStagingStorage
    {
        Task<string> AllocateDrawingImageIdAsync(CancellationToken token);
        Task<string> GetVerifiedDrawingParentAsync(string fileId, Guid requestId, string sha256, CancellationToken token);
        Task StoreDrawingImageOnceAsync(string fileId, Guid requestId, string folderId, string fileName,
            string sha256, byte[] content, CancellationToken token);
        Task DeleteStagedDrawingAsync(string fileId, Guid requestId, string sha256, CancellationToken token);
    }

    internal static class PracticeDrawingUploadOutbox
    {
        internal const byte PracticeKind = 1, ExamKind = 2;
        internal const int MaxActive = 128, MaxRows = 10000, LeaseSeconds = 120, MaxAttempts = 6;
        internal const long MaxPendingBytes = 256L * 1024 * 1024;
        internal const string PendingMessage = "Ảnh đang được lưu; chưa xác nhận nộp. Hãy giữ ảnh và thử lại.";
        internal const string RejectedMessage = "Không lưu được ảnh mới; ảnh đã lưu trước đó không thay đổi.";
        internal const string BusyMessage = "Đang có ảnh chờ lưu hoặc hàng đợi đã đầy. Hãy thử lại sau.";

        internal sealed class Receipt
        {
            public Guid RequestId { get; set; }
            public byte TargetKind { get; set; }
            public int TargetId { get; set; }
            public int QuestionId { get; set; }
            public int StudentId { get; set; }
            public string PayloadSha256 { get; set; }
            public byte TerminalState { get; set; }
            public DateTime? AppliedAtUtc { get; set; }
            public string ErrorCode { get; set; }
            public DateTime? AppliedAtLegacyLocal => AppliedAtUtc.HasValue
                ? DateTime.SpecifyKind(AppliedAtUtc.Value, DateTimeKind.Utc).ToLocalTime() : (DateTime?)null;
            public bool Applied => TerminalState == 1;
            public bool Rejected => TerminalState == 2;
        }

        internal sealed class Intent
        {
            public Guid RequestId { get; set; }
            public byte TargetKind { get; set; }
            public int TargetId { get; set; }
            public int QuestionId { get; set; }
            public int StudentId { get; set; }
            public int SchoolId { get; set; }
            public int? ClassId { get; set; }
            public Guid? ExpectedOpenId { get; set; }
            public string ExpectedFileId { get; set; }
            public long? ExpectedAnswerRevision { get; set; }
            public DateTime? ExpectedExpiresAt { get; set; }
            public byte[] Payload { get; set; }
            public string PayloadSha256 { get; set; }
            public int PayloadLength { get; set; }
            public string FolderPathJson { get; set; }
            public string FileName { get; set; }
            public string StageFileId { get; set; }
            public byte TerminalState { get; set; }
            public DateTime CreatedAtUtc { get; set; }
            public DateTime? AvailableAtUtc { get; set; }
            public DateTime? LeaseUntilUtc { get; set; }
            public Guid? LeaseToken { get; set; }
            public int Attempts { get; set; }
            public DateTime? CompletedAtUtc { get; set; }
            public DateTime? AppliedAtUtc { get; set; }
            public string ErrorCode { get; set; }
            public string CleanupFileId { get; set; }
            public Guid? CleanupRequestId { get; set; }
            public string CleanupSha256 { get; set; }
            public int CleanupAttempts { get; set; }
        }

        private sealed class PriorMarker
        {
            public Guid RequestId { get; set; }
            public string PayloadSha256 { get; set; }
        }

        private static Task<PriorMarker> FindPriorMarkerAsync(ItExamDbContext db, Intent row, string fileId, CancellationToken stopping) =>
            db.Database.SqlQuery<PriorMarker>(@"
SELECT RequestId,PayloadSha256 FROM dbo.PracticeDrawingUploadIntents WHERE StageFileId=@file AND TerminalState=1
AND TargetKind=@kind AND TargetId=@target AND QuestionId=@question AND StudentId=@student AND SchoolId=@school;",
                Arg("@file", fileId), Arg("@kind", row.TargetKind), Arg("@target", row.TargetId), Arg("@question", row.QuestionId),
                Arg("@student", row.StudentId), Arg("@school", row.SchoolId)).SingleOrDefaultAsync(stopping);

        private sealed class Budget
        {
            public long ActiveCount { get; set; }
            public long PendingBytes { get; set; }
            public long TotalCount { get; set; }
        }

        internal static string Digest(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        internal static bool WithinBudget(long rows, long active, long bytes, int payloadLength) =>
            rows >= 0 && rows < MaxRows && active >= 0 && active < MaxActive && bytes >= 0 &&
            payloadLength > 0 && payloadLength <= ExamPracticeRules.MaxImageBytes && bytes <= MaxPendingBytes - payloadLength;

        private static SqlParameter Arg(string name, object value) => new SqlParameter(name, value ?? DBNull.Value);
        private static SqlParameter Key(Guid? id) => new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = (object)id ?? DBNull.Value };

        internal static async Task<Receipt> ReadReceiptAsync(ItExamDbContext db, Guid requestId, byte kind, int targetId,
            int questionId, int studentId, string sha256)
        {
            var receipt = await db.Database.SqlQuery<Receipt>(@"
SELECT RequestId,TargetKind,TargetId,QuestionId,StudentId,PayloadSha256,TerminalState,AppliedAtUtc,ErrorCode
FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@id", Key(requestId)).SingleOrDefaultAsync();
            if (receipt == null) return null;
            if (receipt.TargetKind != kind || receipt.TargetId != targetId || receipt.QuestionId != questionId ||
                receipt.StudentId != studentId || !string.Equals(receipt.PayloadSha256, sha256, StringComparison.Ordinal))
                throw new InvalidOperationException("Mã lưu ảnh không khớp yêu cầu.");
            return receipt;
        }

        // Called only under the same transaction as the validated target row. Global lock serializes
        // the count/bytes/ref checks; no Drive call or await of external work inside this transaction.
        internal static async Task<bool> EnqueueAsync(ItExamDbContext db, Intent row)
        {
            QaIsolation.ThrowIfEnabled();
            if (db.Database.CurrentTransaction == null || row.RequestId == Guid.Empty || !ExamPracticeRules.IsPng(row.Payload) ||
                row.FileName?.Length > 256 || row.FolderPathJson?.Length > 2048)
                throw new InvalidOperationException("Yêu cầu lưu ảnh không hợp lệ.");
            int locked = await db.Database.SqlQuery<int>(@"
DECLARE @result int;
EXEC @result=sys.sp_getapplock @Resource='ITExam.DrawingUpload.Budget',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
SELECT @result;").SingleAsync();
            if (locked < 0) return false;

            var receipt = await ReadReceiptAsync(db, row.RequestId, row.TargetKind, row.TargetId, row.QuestionId, row.StudentId, row.PayloadSha256);
            if (receipt != null) return true;
            var budget = await db.Database.SqlQuery<Budget>(@"
SELECT COUNT_BIG(*) AS TotalCount,
COALESCE(SUM(CASE WHEN TerminalState=0 THEN CONVERT(bigint,1) ELSE CONVERT(bigint,0) END),0) AS ActiveCount,
COALESCE(SUM(CONVERT(bigint,COALESCE(DATALENGTH(Payload),0))),0) AS PendingBytes
FROM dbo.PracticeDrawingUploadIntents").SingleAsync();
            if (!WithinBudget(budget.TotalCount, budget.ActiveCount, budget.PendingBytes, row.Payload.Length) ||
                await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.PracticeDrawingUploadIntents WHERE StudentId=@student AND TerminalState=0",
                    Arg("@student", row.StudentId)).SingleAsync() != 0)
                return false;

            int inserted = await db.Database.ExecuteSqlCommandAsync(@"
INSERT dbo.PracticeDrawingUploadIntents(RequestId,TargetKind,TargetId,QuestionId,StudentId,SchoolId,ClassId,
ExpectedOpenId,ExpectedFileId,ExpectedAnswerRevision,ExpectedExpiresAt,Payload,PayloadSha256,PayloadLength,FolderPathJson,FileName,
CreatedAtUtc,AvailableAtUtc) VALUES(@id,@kind,@target,@question,@student,@school,@class,@open,@previous,@revision,@expires,
@payload,@sha,@length,@folder,@name,SYSUTCDATETIME(),SYSUTCDATETIME());",
                Key(row.RequestId), Arg("@kind", row.TargetKind), Arg("@target", row.TargetId), Arg("@question", row.QuestionId),
                Arg("@student", row.StudentId), Arg("@school", row.SchoolId), Arg("@class", row.ClassId),
                new SqlParameter("@open", SqlDbType.UniqueIdentifier) { Value = (object)row.ExpectedOpenId ?? DBNull.Value },
                Arg("@previous", row.ExpectedFileId), Arg("@revision", row.ExpectedAnswerRevision),
                new SqlParameter("@expires", SqlDbType.DateTime) { Value = (object)row.ExpectedExpiresAt ?? DBNull.Value },
                new SqlParameter("@payload", SqlDbType.VarBinary, -1) { Value = row.Payload },
                Arg("@sha", row.PayloadSha256), Arg("@length", row.Payload.Length),
                Arg("@folder", row.FolderPathJson), Arg("@name", row.FileName));
            return inserted == 1;
        }

        internal static Func<ItExamDbContext> OpenLike(ItExamDbContext db)
        {
            var builder = new SqlConnectionStringBuilder(db.Database.Connection.ConnectionString);
            // Production uses a fresh context from the named configuration: an already-open SQL
            // connection may have removed password information from ConnectionString. Tests may
            // reuse only explicit, private LocalDB/loopback fixtures.
            bool privateLocalDb = builder.IntegratedSecurity &&
                string.Equals(builder.DataSource, @"(localdb)\ITExam_CI", StringComparison.OrdinalIgnoreCase);
            bool loopback = builder.DataSource.StartsWith("127.0.0.1,", StringComparison.Ordinal);
            bool disposable = (privateLocalDb || loopback) &&
                builder.InitialCatalog.StartsWith("ITExam_DriveQueue_", StringComparison.Ordinal) &&
                string.IsNullOrEmpty(builder.AttachDBFilename) && string.IsNullOrEmpty(builder.FailoverPartner);
            return () =>
            {
                var independent = new ItExamDbContext();
                if (disposable)
                    independent.Database.Connection.ConnectionString = builder.ConnectionString;
                else
                {
                    // Never silently fall back to a different database after a private-fixture
                    // connection or an injected context. The named runtime configuration must
                    // resolve to the same catalog and SQL endpoint as the originating request.
                    var configured = new SqlConnectionStringBuilder(independent.Database.Connection.ConnectionString);
                    if (!string.Equals(builder.DataSource, configured.DataSource, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(builder.InitialCatalog, configured.InitialCatalog, StringComparison.OrdinalIgnoreCase))
                    {
                        independent.Dispose();
                        throw new InvalidOperationException("Drawing queue connection scope mismatch.");
                    }
                }
                return independent;
            };
        }

        internal static string SafeFailureCategory(string prefix, Exception ex)
        {
            string code = prefix + "-" + ex.GetType().Name;
            for (var cause = ex; cause != null; cause = cause.InnerException)
                if (cause is SqlException sql) { code += "-" + sql.Number; break; }
            return code.Length <= 64 ? code : code.Substring(0, 64);
        }

        internal static async Task RecordClaimFailureAsync(ItExamDbContext db, Guid id, int studentId, Exception ex)
        {
            // The originating connection is known to own this persisted intent. A diagnostic may
            // not override an active worker or terminal receipt.
            try
            {
                await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeDrawingUploadIntents SET ErrorCode=@code
WHERE RequestId=@id AND StudentId=@student AND TerminalState=0 AND LeaseToken IS NULL;",
                    Arg("@code", SafeFailureCategory("claim", ex)), Key(id), Arg("@student", studentId));
            }
            catch { /* still no ACK, leave the durable payload untouched */ }
        }

        private static async Task<bool> RenewAsync(Func<ItExamDbContext> openDb, Guid id, Guid token, CancellationToken stopping)
        {
            using (var db = openDb())
                return await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeDrawingUploadIntents SET LeaseUntilUtc=DATEADD(second,@seconds,SYSUTCDATETIME())
WHERE RequestId=@id AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();",
                    stopping, Key(id), Arg("@token", token), Arg("@seconds", LeaseSeconds)) == 1;
        }

        private static async Task HeartbeatAsync(Func<ItExamDbContext> openDb, Guid id, Guid token, CancellationToken timer,
            CancellationTokenSource operation)
        {
            try
            {
                while (!timer.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(LeaseSeconds / 4), timer);
                    if (!await RenewAsync(openDb, id, token, timer)) { operation.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) when (timer.IsCancellationRequested) { }
            catch (Exception ex)
            {
                operation.Cancel();
                Trace.TraceWarning("Drawing upload lease renewal failed: {0}", ex.GetType().Name);
            }
        }

        internal static async Task<bool> ProcessNextAsync(Func<ItExamDbContext> openDb, IPracticeFileStorage ordinary,
            IPracticeDrawingStagingStorage staging, PracticeFolderResolver folders, Guid? requestId, CancellationToken stopping)
        {
            if (QaIsolation.Enabled || staging == null) return false;
            stopping.ThrowIfCancellationRequested();
            Guid token = Guid.NewGuid();
            Intent row;
            using (var db = openDb())
            using (var claim = db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                // A pooled session can retain SERIALIZABLE from enqueue (SQL error 650
                // for READPAST). Explicitly set the short claim isolation before selecting,
                // and commit the lease before any remote work.
                row = await db.Database.SqlQuery<Intent>(@"
;WITH next_item AS (
 SELECT TOP(1) * FROM dbo.PracticeDrawingUploadIntents WITH (UPDLOCK,READPAST,READCOMMITTEDLOCK)
 WHERE (@id IS NULL OR RequestId=@id) AND AvailableAtUtc<=SYSUTCDATETIME()
 AND (LeaseUntilUtc IS NULL OR LeaseUntilUtc<=SYSUTCDATETIME()) AND
 (TerminalState=0 OR CleanupFileId IS NOT NULL)
 ORDER BY CASE WHEN TerminalState=0 THEN 0 ELSE 1 END,AvailableAtUtc,CreatedAtUtc,RequestId
)
UPDATE next_item SET LeaseToken=@token,LeaseUntilUtc=DATEADD(second,@seconds,SYSUTCDATETIME()),
 Attempts=CASE WHEN TerminalState=0 AND Attempts<100 THEN Attempts+1 ELSE Attempts END,
 CleanupAttempts=CASE WHEN TerminalState<>0 AND CleanupAttempts<100 THEN CleanupAttempts+1 ELSE CleanupAttempts END
OUTPUT inserted.*;", Key(requestId), Arg("@token", token), Arg("@seconds", LeaseSeconds)).SingleOrDefaultAsync(stopping);
                claim.Commit();
            }
            if (row == null) return false;

            using (var operation = CancellationTokenSource.CreateLinkedTokenSource(stopping))
            using (var renewing = CancellationTokenSource.CreateLinkedTokenSource(stopping))
            using (var fence = new DriveMutationLease(ct => RenewAsync(openDb, row.RequestId, token, ct), operation.Token))
            {
                Task heartbeat = HeartbeatAsync(openDb, row.RequestId, token, renewing.Token, operation);
                try
                {
                    if (row.TerminalState != 0)
                        await CleanupAsync(openDb, ordinary, staging, row, token, operation.Token);
                    else if (row.Attempts > MaxAttempts || row.CreatedAtUtc < DateTime.UtcNow.AddMinutes(-15))
                        await FinishRejectedAsync(openDb, row, token, "expired", operation.Token);
                    else
                    {
                        if (!await ValidTargetAsync(openDb, row, operation.Token))
                        {
                            await FinishRejectedAsync(openDb, row, token, "target-changed", operation.Token);
                            return true;
                        }
                        string folderId = null;
                        if (!string.IsNullOrWhiteSpace(row.ExpectedFileId))
                        {
                            PriorMarker prior;
                            using (var db = openDb())
                                prior = await FindPriorMarkerAsync(db, row, row.ExpectedFileId, operation.Token);
                            if (prior != null)
                            {
                                try { folderId = await staging.GetVerifiedDrawingParentAsync(row.ExpectedFileId, prior.RequestId,
                                    prior.PayloadSha256, operation.Token); }
                                catch (Google.GoogleApiException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound) { }
                                catch (InvalidOperationException) { }
                            }
                            // Legacy/unknown previous image has no scoped request marker; derive the
                            // authorized target's own folder path, never reuse that prior parent.
                        }
                        if (folderId == null)
                            folderId = await folders.ResolveAsync(JsonConvert.DeserializeObject<List<PracticeFolderSegment>>(row.FolderPathJson));
                        if (string.IsNullOrWhiteSpace(row.StageFileId))
                        {
                            string allocated = await staging.AllocateDrawingImageIdAsync(operation.Token);
                            using (var db = openDb())
                            {
                                int updated = await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeDrawingUploadIntents SET StageFileId=@file
WHERE RequestId=@id AND TerminalState=0 AND StageFileId IS NULL AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();",
                                    operation.Token, Arg("@file", allocated), Key(row.RequestId), Arg("@token", token));
                                if (updated != 1) throw new DriveMutationLeaseLostException();
                            }
                            row.StageFileId = allocated;
                        }
                        await staging.StoreDrawingImageOnceAsync(row.StageFileId, row.RequestId, folderId, row.FileName,
                            row.PayloadSha256, row.Payload, operation.Token);
                        await DriveMutationLease.CheckAsync(true, operation.Token);
                        await ApplyAsync(openDb, row, token, operation.Token);
                    }
                }
                catch (DriveMutationLeaseLostException) { }
                catch (OperationCanceledException) when (operation.IsCancellationRequested && !stopping.IsCancellationRequested) { }
                catch (Exception ex) when (!(ex is OperationCanceledException && stopping.IsCancellationRequested))
                {
                    // Persist a bounded category, never the provider/SQL message or credential data.
                    string code = SafeFailureCategory("retry", ex);
                    Trace.TraceWarning("Drawing outbox operation deferred: {0}", code);
                    await RetryAsync(openDb, row, token, code, stopping);
                }
                finally { renewing.Cancel(); await heartbeat; }
            }
            return true;
        }

        private static async Task<bool> ValidTargetAsync(Func<ItExamDbContext> openDb, Intent row, CancellationToken token)
        {
            using (var db = openDb())
            {
                if (!await CurrentStudentAsync(db, row, token)) return false;
                if (row.TargetKind == PracticeKind)
                {
                    var p = await db.StudentPractices.AsNoTracking().Include(x => x.Topic)
                        .SingleOrDefaultAsync(x => x.Id == row.TargetId, token);
                    return !await PracticeClosureIntent.HasActiveAsync(db, row.TargetId, token) &&
                        PracticeMatches(p, row) && await CurrentPracticeGradeAsync(db, row, p.Topic.Grade, token);
                }
                var a = await db.ExamAttempts.AsNoTracking().Include(x => x.Exam)
                    .SingleOrDefaultAsync(x => x.Id == row.TargetId, token);
                var answer = await db.ExamAttemptAnswers.AsNoTracking().Include(x => x.Question)
                    .SingleOrDefaultAsync(x => x.AttemptId == row.TargetId && x.QuestionId == row.QuestionId, token);
                var artifact = await db.ExamPracticeArtifacts.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.AttemptId == row.TargetId && x.QuestionId == row.QuestionId, token);
                return ExamMatches(a, answer, artifact, row);
            }
        }

        private static Task<bool> CurrentStudentAsync(ItExamDbContext db, Intent row, CancellationToken token) =>
            db.Users.AsNoTracking().AnyAsync(u => u.Id == row.StudentId && u.Role == UserRole.Student &&
                u.IsActive && u.SchoolId == row.SchoolId && u.ClassId == row.ClassId, token);

        private static Task<bool> CurrentPracticeGradeAsync(ItExamDbContext db, Intent row, GradeLevel grade, CancellationToken token) =>
            db.Users.AsNoTracking().AnyAsync(u => u.Id == row.StudentId && u.SchoolClass != null && u.SchoolClass.Grade == grade, token);

        internal static bool PracticeMatches(StudentPractice p, Intent row, DateTime? legacyNow = null) =>
            p != null && p.StudentId == row.StudentId && (!p.ClassId.HasValue || p.ClassId == row.ClassId) &&
            p.Topic?.IsPublished == true && p.Topic.SchoolId == row.SchoolId && p.AppType == WorkspaceAppType.DrawIO &&
            p.StorageVersion == PracticeStorageVersions.V2 && p.Status == PracticeStatus.InProgress &&
            p.AccessMode == WorkspaceAccessMode.AnyoneCanEdit && p.WorkspaceOpenId == row.ExpectedOpenId &&
            p.EditExpiresAt == row.ExpectedExpiresAt && !(p.EditExpiresAt <= (legacyNow ?? SystemClock.Instance.LegacyLocalNow())) &&
            string.Equals(p.DrawingFileId, row.ExpectedFileId, StringComparison.Ordinal);

        internal static bool ExamMatches(ExamAttempt a, ExamAttemptAnswer answer, ExamPracticeArtifact artifact, Intent row,
            DateTime? legacyNow = null)
        {
            var question = ExamWorkflowService.PinnedQuestion(answer);
            return a != null && a.StudentId == row.StudentId && a.Exam?.SchoolId == row.SchoolId &&
                a.ExpiresAt == row.ExpectedExpiresAt && ExamWorkflowService.AcceptsAnswers(a, legacyNow ?? SystemClock.Instance.LegacyLocalNow()) &&
                answer != null && answer.AnswerRevision == row.ExpectedAnswerRevision &&
                question != null && ExamPracticeRules.IsPractice(question.QuestionType) &&
                CloudPracticeQuestionHelper.TryReadOptions(question.OptionsJson, out var options) && options.AppType == WorkspaceAppType.DrawIO &&
                (artifact == null ? row.ExpectedFileId == null : artifact.StudentId == row.StudentId &&
                    artifact.SchoolId == row.SchoolId && artifact.AppType == WorkspaceAppType.DrawIO &&
                    artifact.StorageVersion == PracticeStorageVersions.V2 &&
                    string.Equals(artifact.DrawingFileId, row.ExpectedFileId, StringComparison.Ordinal));
        }

        private static async Task ApplyAsync(Func<ItExamDbContext> openDb, Intent row, Guid token, CancellationToken stopping)
        {
            // The target and queue token are checked again in one short SQL transaction after Drive.
            using (var db = openDb())
            using (var transaction = db.Database.BeginTransaction(IsolationLevel.RepeatableRead))
            {
                DateTime nowUtc, legacyNow;
                bool valid;
                if (row.TargetKind == PracticeKind)
                {
                    await PracticeWorkspaceService.LockPracticeForUpdateAsync(db, row.TargetId);
                    var practice = await db.StudentPractices.Include(p => p.Topic).SingleOrDefaultAsync(p => p.Id == row.TargetId, stopping);
                    bool scopeValid = practice?.Topic != null && !await PracticeClosureIntent.HasActiveAsync(db, row.TargetId, stopping) &&
                        await CurrentStudentAsync(db, row, stopping) && await CurrentPracticeGradeAsync(db, row, practice.Topic.Grade, stopping);
                    // Sample once after the target lock and authorization checks. New receipt
                    // stores UTC; existing SQL datetime business values retain legacy basis.
                    nowUtc = SystemClock.Instance.UtcNow;
                    legacyNow = nowUtc.ToLocalTime();
                    valid = scopeValid && PracticeMatches(practice, row, legacyNow);
                    if (valid) practice.DrawingFileId = row.StageFileId;
                }
                else
                {
                    await ExamPracticeCaptureOutbox.LockAttemptAsync(db, row.TargetId, stopping);
                    var attempt = await db.ExamAttempts.Include(a => a.Exam).SingleOrDefaultAsync(a => a.Id == row.TargetId, stopping);
                    var answer = await db.ExamAttemptAnswers.Include(a => a.Question)
                        .SingleOrDefaultAsync(a => a.AttemptId == row.TargetId && a.QuestionId == row.QuestionId, stopping);
                    var artifact = await db.ExamPracticeArtifacts.SingleOrDefaultAsync(a =>
                        a.AttemptId == row.TargetId && a.QuestionId == row.QuestionId, stopping);
                    bool scopeValid = await CurrentStudentAsync(db, row, stopping);
                    nowUtc = SystemClock.Instance.UtcNow;
                    legacyNow = nowUtc.ToLocalTime();
                    valid = scopeValid && ExamMatches(attempt, answer, artifact, row, legacyNow);
                    if (valid)
                    {
                        if (artifact == null)
                        {
                            artifact = new ExamPracticeArtifact { AttemptId = row.TargetId, QuestionId = row.QuestionId,
                                SchoolId = row.SchoolId, StudentId = row.StudentId, AppType = WorkspaceAppType.DrawIO,
                                StorageVersion = PracticeStorageVersions.V2, CreatedAt = legacyNow };
                            db.ExamPracticeArtifacts.Add(artifact);
                        }
                        artifact.DrawingFileId = row.StageFileId;
                        artifact.Content = null;
                        artifact.ContentType = "image/png";
                        artifact.CapturedAt = legacyNow;
                        artifact.CaptureError = null;
                        artifact.UpdatedAt = legacyNow;
                        ExamPracticeService.MarkAnswer(answer, "uploaded", legacyNow);
                    }
                }
                if (valid) await db.SaveChangesAsync(stopping);
                int updated = await FinishAsync(db, row, token, valid, nowUtc, valid ? null : "target-changed", stopping);
                if (updated != 1) throw new DriveMutationLeaseLostException(); // rolls back pointer/answer
                transaction.Commit();
            }
        }

        private static async Task<int> FinishAsync(ItExamDbContext db, Intent row, Guid token, bool applied,
            DateTime nowUtc, string error, CancellationToken stopping)
        {
            var cleanup = applied ? row.ExpectedFileId : row.StageFileId;
            PriorMarker marker = null;
            if (!string.IsNullOrWhiteSpace(cleanup))
            {
                if (!applied)
                    marker = new PriorMarker { RequestId = row.RequestId, PayloadSha256 = row.PayloadSha256 };
                else if (cleanup != row.StageFileId)
                    marker = await FindPriorMarkerAsync(db, row, cleanup, stopping);
            }
            if (marker == null)
            {
                if (applied && !string.IsNullOrWhiteSpace(cleanup)) error = "previous-unverified-retained";
                cleanup = null; // Never delete a legacy/unrelated image just because a pointer changed.
            }
            return await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeDrawingUploadIntents SET TerminalState=@state,Payload=NULL,CompletedAtUtc=SYSUTCDATETIME(),
 AppliedAtUtc=@applied,ErrorCode=@error,CleanupFileId=@cleanup,CleanupRequestId=@cleanupRequest,CleanupSha256=@cleanupHash,
 AvailableAtUtc=CASE WHEN @cleanup IS NULL THEN NULL WHEN @state=2 THEN DATEADD(minute,15,SYSUTCDATETIME()) ELSE SYSUTCDATETIME() END,
 LeaseToken=NULL,LeaseUntilUtc=NULL
WHERE RequestId=@id AND TerminalState=0 AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();", stopping,
                Arg("@state", applied ? 1 : 2), new SqlParameter("@applied", SqlDbType.DateTime2) { Scale = 7, Value = applied ? (object)nowUtc : DBNull.Value },
                Arg("@error", error), new SqlParameter("@cleanup", SqlDbType.NVarChar, 128) { Value = (object)cleanup ?? DBNull.Value },
                new SqlParameter("@cleanupRequest", SqlDbType.UniqueIdentifier) { Value = (object)marker?.RequestId ?? DBNull.Value },
                new SqlParameter("@cleanupHash", SqlDbType.Char, 64) { Value = (object)marker?.PayloadSha256 ?? DBNull.Value },
                Key(row.RequestId), Arg("@token", token));
        }

        private static async Task FinishRejectedAsync(Func<ItExamDbContext> openDb, Intent row, Guid token, string code, CancellationToken stopping)
        {
            using (var db = openDb())
                if (await FinishAsync(db, row, token, false, SystemClock.Instance.UtcNow, code, stopping) != 1)
                    throw new DriveMutationLeaseLostException();
        }

        private static async Task CleanupAsync(Func<ItExamDbContext> openDb, IPracticeFileStorage ordinary,
            IPracticeDrawingStagingStorage staging, Intent row, Guid token, CancellationToken stopping)
        {
            var fileId = row.CleanupFileId;
            using (var db = openDb())
            {
                if (await db.StudentPractices.AsNoTracking().AnyAsync(p => p.DrawingFileId == fileId, stopping) ||
                    await db.ExamPracticeArtifacts.AsNoTracking().AnyAsync(a => a.DrawingFileId == fileId, stopping))
                    throw new InvalidOperationException("Ảnh còn được sử dụng.");
            }
            if (!row.CleanupRequestId.HasValue || string.IsNullOrWhiteSpace(row.CleanupSha256))
                throw new InvalidOperationException("Ảnh chờ dọn chưa có bằng chứng mã yêu cầu.");
            await staging.DeleteStagedDrawingAsync(fileId, row.CleanupRequestId.Value, row.CleanupSha256, stopping);
            using (var db = openDb())
                await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeDrawingUploadIntents SET CleanupFileId=NULL,CleanupRequestId=NULL,CleanupSha256=NULL,AvailableAtUtc=NULL,LeaseToken=NULL,LeaseUntilUtc=NULL
WHERE RequestId=@id AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();", stopping, Key(row.RequestId), Arg("@token", token));
        }

        private static async Task RetryAsync(Func<ItExamDbContext> openDb, Intent row, Guid token, string errorCode, CancellationToken stopping)
        {
            // Keep pending bytes until a durable terminal outcome; cleanup failures retain the
            // exact ID/marker for reconciliation. Bounded terminal retention and total-row cap.
            bool cleanup = row.TerminalState != 0;
            int attempts = cleanup ? row.CleanupAttempts : row.Attempts;
            if (cleanup && attempts >= 10)
            {
                using (var db = openDb())
                    await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeDrawingUploadIntents SET AvailableAtUtc=NULL,LeaseToken=NULL,LeaseUntilUtc=NULL,ErrorCode='cleanup-review'
WHERE RequestId=@id AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();", stopping, Key(row.RequestId), Arg("@token", token));
                return;
            }
            using (var db = openDb())
                await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeDrawingUploadIntents SET AvailableAtUtc=DATEADD(second,@delay,SYSUTCDATETIME()),LeaseToken=NULL,LeaseUntilUtc=NULL,ErrorCode=@error
WHERE RequestId=@id AND LeaseToken=@token AND LeaseUntilUtc>SYSUTCDATETIME();", stopping,
                    Arg("@delay", Math.Min(300, 5 * (1 << Math.Min(6, Math.Max(0, attempts - 1))))), Arg("@error", errorCode),
                    Key(row.RequestId), Arg("@token", token));
        }

        internal static async Task CollectExpiredMetadataAsync(Func<ItExamDbContext> openDb, CancellationToken token)
        {
            using (var db = openDb())
                await db.Database.ExecuteSqlCommandAsync(@"
DELETE TOP(200) FROM dbo.PracticeDrawingUploadIntents
WHERE TerminalState<>0 AND Payload IS NULL AND CleanupFileId IS NULL AND LeaseToken IS NULL
AND CompletedAtUtc<DATEADD(day,-7,SYSUTCDATETIME());", token);
        }
    }

    internal sealed class PracticeDrawingUploadWorker : IRegisteredObject
    {
        private static int _started, _running;
        private static DateTime _nextCleanupUtc;
        private readonly Timer _timer;
        private PracticeDrawingUploadWorker()
        {
            _timer = new Timer(_ => Wake(), null, Timeout.Infinite, Timeout.Infinite);
            HostingEnvironment.RegisterObject(this);
            _timer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(5));
        }
        internal static void Start()
        {
            if (!QaIsolation.Enabled && HostingEnvironment.IsHosted && Interlocked.Exchange(ref _started, 1) == 0)
                _ = new PracticeDrawingUploadWorker();
        }
        public void Stop(bool immediate) { _timer.Dispose(); HostingEnvironment.UnregisterObject(this); }
        internal static void Wake()
        {
            if (QaIsolation.Enabled || !HostingEnvironment.IsHosted || Interlocked.Exchange(ref _running, 1) != 0) return;
            try
            {
                HostingEnvironment.QueueBackgroundWorkItem(async stopping =>
                {
                    try
                    {
                        Func<ItExamDbContext> open = () => new ItExamDbContext();
                        var storage = new GoogleDriveStorageProvider();
                        var folders = new PracticeFolderResolver(new SqlPracticeFolderStore(), storage);
                        for (int i = 0; i < 4 && !stopping.IsCancellationRequested; i++)
                            if (!await PracticeDrawingUploadOutbox.ProcessNextAsync(open, storage, storage, folders, null, stopping)) break;
                        if (DateTime.UtcNow >= _nextCleanupUtc)
                        {
                            await PracticeDrawingUploadOutbox.CollectExpiredMetadataAsync(open, stopping);
                            _nextCleanupUtc = DateTime.UtcNow.AddMinutes(15);
                        }
                    }
                    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
                    catch (Exception ex) { Trace.TraceWarning("Drawing outbox worker: {0}", ex.GetType().Name); }
                    finally { Interlocked.Exchange(ref _running, 0); }
                });
            }
            catch (InvalidOperationException) { Interlocked.Exchange(ref _running, 0); }
        }
    }
}
