using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Models.Entities;

namespace itexam_v2.Services.Admin
{
    internal enum ImportLedgerDecision { Denied, Accepted, Existing, Unknown }
    internal sealed class ImportLedgerAdmissionResult
    {
        internal ImportLedgerDecision Decision { get; set; }
        internal Guid JobId { get; set; }
    }
    internal sealed class ImportLedgerAuthority
    {
        internal int OwnerId { get; private set; }
        internal int? OwnerSchoolId { get; private set; }
        internal int DestinationSchoolId { get; private set; }
        internal string SchoolYear { get; private set; }
        private readonly byte[] _sessionDigest, _stampDigest;
        internal byte[] SessionDigest => _sessionDigest==null?null:(byte[])_sessionDigest.Clone();
        internal byte[] StampDigest => _stampDigest==null?null:(byte[])_stampDigest.Clone();
        internal ImportLedgerAuthority(int ownerId,int? ownerSchool,int destination,string year,byte[] session,byte[] stamp)
        {
            OwnerId=ownerId; OwnerSchoolId=ownerSchool; DestinationSchoolId=destination; SchoolYear=string.IsNullOrWhiteSpace(year)?null:year.Trim();
            _sessionDigest=session==null?null:(byte[])session.Clone(); _stampDigest=stamp==null?null:(byte[])stamp.Clone();
        }
        internal bool IsValid => OwnerId>0 && DestinationSchoolId>0 && (!OwnerSchoolId.HasValue||OwnerSchoolId==DestinationSchoolId)
            && (SchoolYear==null||Regex.IsMatch(SchoolYear,@"\A[0-9]{4}-[0-9]{4}\z")) &&
            _sessionDigest?.Length==32 && _stampDigest?.Length==32;
        internal ImportEnvelopeScope Scope(Guid job,int ordinal,ImportEnvelopeKind kind) =>
            new ImportEnvelopeScope(job,OwnerId,DestinationSchoolId,ordinal,kind);
    }
    internal sealed class ImportLedgerInput
    {
        internal int Ordinal { get; private set; }
        private readonly byte[] _cipher;
        internal byte[] Cipher => _cipher==null?null:(byte[])_cipher.Clone();
        internal int ResultReservation { get; private set; }
        internal ImportLedgerInput(int ordinal,byte[] cipher,int resultReservation)
        { Ordinal=ordinal; _cipher=cipher==null?null:(byte[])cipher.Clone(); ResultReservation=resultReservation; }
    }
    internal sealed class ImportLedgerReceipt
    {
        internal int CreatedUserId { get; set; }
        internal byte[] Cipher { get; set; }
    }

    // Dormant SQL-only primitive. No controller, background job, preview or UI
    // calls it in phase two. Caller must later derive prepared accounts solely
    // from the authenticated exact pending envelope, outside SQL transaction.
    internal sealed partial class AdminStudentImportLedgerStore
    {
        internal const int MaxActive=16, MaxRetained=128;
        internal const long MaxJobBytes=16L*1024*1024, MaxGlobalBytes=64L*1024*1024;
        private const string BudgetLock="ITExam.AdminStudentImport.Budget";
        private readonly ItExamDbContext _db;
        internal AdminStudentImportLedgerStore(ItExamDbContext db) { _db=db??throw new ArgumentNullException(nameof(db)); }

        private static SqlParameter P(string name,object value) => new SqlParameter(name,value??DBNull.Value);
        private static SqlParameter Binary(string name,byte[] value) => new SqlParameter(name,SqlDbType.VarBinary,-1){Value=value};
        private static SqlParameter NullableInt(string name,int? value) => new SqlParameter(name,SqlDbType.Int){Value=(object)value??DBNull.Value};
        private static SqlParameter Year(string name,string value) => new SqlParameter(name,SqlDbType.NVarChar,20){Value=(object)value??DBNull.Value};
        private static SqlCommand Cmd(SqlConnection c,SqlTransaction t,string sql,params SqlParameter[] parameters)
        {
            var cmd=c.CreateCommand(); cmd.Transaction=t; cmd.CommandTimeout=12; cmd.CommandText=sql;
            cmd.Parameters.AddRange(parameters); return cmd;
        }
        private static int Run(SqlConnection c,SqlTransaction t,string sql,params SqlParameter[] args)
        { using(var cmd=Cmd(c,t,sql,args)) return cmd.ExecuteNonQuery(); }
        private static object Scalar(SqlConnection c,SqlTransaction t,string sql,params SqlParameter[] args)
        { using(var cmd=Cmd(c,t,sql,args)) return cmd.ExecuteScalar(); }

        // One owned SQL transaction, no caller or ambient enlistment. Unknown
        // commit is distinct from a definitive denial; caller must reread nonce/ledger.
        private T Owned<T>(Func<SqlConnection,SqlTransaction,T> operation,T unavailable)
        {
            var c=_db.Database.Connection as SqlConnection;
            if(c==null||c.State!=ConnectionState.Closed||_db.Database.CurrentTransaction!=null||
                System.Transactions.Transaction.Current!=null) return unavailable;
            try
            {
                c.Open();
                using(var tx=c.BeginTransaction(IsolationLevel.ReadCommitted))
                {
                    T result=operation(c,tx); tx.Commit(); return result;
                }
            }
            catch(Exception) { return unavailable; } // no raw SQL/credential/result detail emitted
            finally { try { if(c.State!=ConnectionState.Closed) c.Close(); } catch(Exception) { /* no raw provider/config detail escapes cleanup */ } }
        }

        private static bool OwnerCurrent(SqlConnection c,SqlTransaction t,ImportLedgerAuthority a)
        {
            using(var cmd=Cmd(c,t,@"SELECT IsActive,Role,SchoolId,SecurityStamp,ActiveSessionStamp FROM dbo.Users WITH (UPDLOCK,HOLDLOCK) WHERE Id=@id",
                P("@id",a.OwnerId)))
            using(var rd=cmd.ExecuteReader())
            {
                if(!rd.Read()||!rd.GetBoolean(0)||rd.GetInt32(1)!=(int)UserRole.Admin||
                    (rd.IsDBNull(2)?(int?)null:rd.GetInt32(2))!=a.OwnerSchoolId||rd.IsDBNull(3)||rd.IsDBNull(4)) return false;
                string stamp=rd.GetString(3);
                if(!string.Equals(stamp,rd.GetString(4),StringComparison.Ordinal)) return false;
                var bytes=Encoding.UTF8.GetBytes(stamp);
                try{return AdminStudentImportEnvelopeProtector.SameDigest(AdminStudentImportEnvelopeProtector.Digest(bytes),a.StampDigest);}
                finally{Array.Clear(bytes,0,bytes.Length);}
            }
        }

        private static bool DestinationCurrent(SqlConnection c,SqlTransaction t,ImportLedgerAuthority a) =>
            (int)Scalar(c,t,"SELECT COUNT(*) FROM dbo.Schools WITH (HOLDLOCK) WHERE Id=@id AND IsActive=1",P("@id",a.DestinationSchoolId))==1;

        private sealed class Job
        {
            internal Guid Id; internal int Owner; internal int? OwnerSchool; internal int Destination;
            internal string Year; internal byte[] Workbook,Session,Stamp; internal int Total,Processed;
            internal bool Terminal; internal long InputBytes,ResultBytes,Reserved;
            internal byte State; internal Guid? Lease; internal DateTime Deadline; internal DateTime? LeaseUntil,Cancel,ReceiptUntil;
        }
        private static Job ReadJob(SqlConnection c,SqlTransaction t,Guid? id,int owner,Guid? nonce)
        {
            using(var cmd=Cmd(c,t,@"SELECT JobId,OwnerUserId,OwnerSchoolId,DestinationSchoolId,SchoolYear,WorkbookSha256,SessionSha256,StampSha256,
TotalRows,ProcessedRows,IsTerminal,InputCipherBytes,ResultCipherBytes,ReservedCipherBytes,State,LeaseToken,DeadlineUtc,LeaseUntilUtc,
CancelRequestedAtUtc,ReceiptExpiresAtUtc FROM dbo.AdminStudentImportJobs WITH (UPDLOCK,HOLDLOCK)
WHERE (@id IS NOT NULL AND JobId=@id) OR (@id IS NULL AND OwnerUserId=@owner AND RequestNonce=@nonce)",
                new SqlParameter("@id",SqlDbType.UniqueIdentifier){Value=(object)id??DBNull.Value},P("@owner",owner),
                new SqlParameter("@nonce",SqlDbType.UniqueIdentifier){Value=(object)nonce??DBNull.Value}))
            using(var rd=cmd.ExecuteReader())
            {
                if(!rd.Read()) return null;
                return new Job{Id=rd.GetGuid(0),Owner=rd.GetInt32(1),OwnerSchool=rd.IsDBNull(2)?(int?)null:rd.GetInt32(2),
                    Destination=rd.GetInt32(3),Year=rd.IsDBNull(4)?null:rd.GetString(4),Workbook=(byte[])rd[5],Session=(byte[])rd[6],
                    Stamp=(byte[])rd[7],Total=rd.GetInt32(8),Processed=rd.GetInt32(9),Terminal=rd.GetBoolean(10),
                    InputBytes=rd.GetInt64(11),ResultBytes=rd.GetInt64(12),Reserved=rd.GetInt64(13),State=rd.GetByte(14),
                    Lease=rd.IsDBNull(15)?(Guid?)null:rd.GetGuid(15),Deadline=rd.GetDateTime(16),
                    LeaseUntil=rd.IsDBNull(17)?(DateTime?)null:rd.GetDateTime(17),Cancel=rd.IsDBNull(18)?(DateTime?)null:rd.GetDateTime(18),
                    ReceiptUntil=rd.IsDBNull(19)?(DateTime?)null:rd.GetDateTime(19)};
            }
        }
        private static bool Matches(Job j,ImportLedgerAuthority a) => j!=null&&j.Owner==a.OwnerId&&j.OwnerSchool==a.OwnerSchoolId&&
            j.Destination==a.DestinationSchoolId&&string.Equals(j.Year,a.SchoolYear,StringComparison.Ordinal)&&
            AdminStudentImportEnvelopeProtector.SameDigest(j.Session,a.SessionDigest)&&AdminStudentImportEnvelopeProtector.SameDigest(j.Stamp,a.StampDigest);
        // Cross-table invariants are not expressible as CHECK constraints. Verify
        // ledger totals and actual ciphertext bytes inside the same owned transaction.
        private static bool Reconciled(SqlConnection c,SqlTransaction t,Guid job,bool initial=false) =>
            (int)Scalar(c,t,@"SELECT CASE WHEN j.TotalRows=a.Total AND j.CreatedRows=a.Created AND j.ErrorRows=a.Errors
AND j.ProcessedRows=a.Created+a.Errors AND j.StoppedRows=a.Stopped AND j.InputCipherBytes=a.InputBytes AND j.ResultCipherBytes=a.ResultBytes
AND (@initial=0 OR j.ReservedCipherBytes=a.InputBytes+a.ReservedResults) THEN 1 ELSE 0 END
FROM dbo.AdminStudentImportJobs j CROSS APPLY(
 SELECT COUNT_BIG(*) AS Total,COALESCE(SUM(CASE WHEN Outcome=1 THEN 1 ELSE 0 END),0) AS Created,
 COALESCE(SUM(CASE WHEN Outcome=2 THEN 1 ELSE 0 END),0) AS Errors,COALESCE(SUM(CASE WHEN Outcome=3 THEN 1 ELSE 0 END),0) AS Stopped,
 COALESCE(SUM(DATALENGTH(InputCipher)),0) AS InputBytes,COALESCE(SUM(DATALENGTH(ResultCipher)),0) AS ResultBytes,
 COALESCE(SUM(CONVERT(bigint,ReservedResultBytes)),0) AS ReservedResults
 FROM dbo.AdminStudentImportRows WHERE JobId=j.JobId) a WHERE j.JobId=@id;",P("@id",job),P("@initial",initial?1:0))==1;

        private static ImportLedgerAdmissionResult Decision(ImportLedgerDecision d,Guid id=default(Guid)) =>
            new ImportLedgerAdmissionResult{Decision=d,JobId=id};

        internal ImportLedgerAdmissionResult Admit(PreparedImportAdmission prepared)=>AdmitCore(prepared,false);
        internal ImportLedgerAdmissionResult AdmitActivated(PreparedImportAdmission prepared)=>AdmitCore(prepared,true);
        private ImportLedgerAdmissionResult AdmitCore(PreparedImportAdmission prepared,bool activated)
        {
            if(prepared==null||prepared.IssuedUtc.Kind!=DateTimeKind.Utc||prepared.ExpiresUtc.Kind!=DateTimeKind.Utc||
                DateTime.UtcNow<prepared.IssuedUtc||DateTime.UtcNow>=prepared.ExpiresUtc)
                return Decision(ImportLedgerDecision.Denied);
            return AdmitProtected(prepared.JobId,prepared.Nonce,prepared.Authority,prepared.WorkbookDigest,prepared.Rows,prepared.IssuedUtc,prepared.ExpiresUtc,activated);
        }

        private ImportLedgerAdmissionResult AdmitProtected(Guid jobId,Guid nonce,ImportLedgerAuthority a,byte[] workbookDigest,
            IReadOnlyList<ImportLedgerInput> rows,DateTime issuedUtc,DateTime expiresUtc,bool activated)
        {
            if(jobId==Guid.Empty||nonce==Guid.Empty||a?.IsValid!=true||workbookDigest?.Length!=32||
                rows==null||rows.Count<1||rows.Count>1000) return Decision(ImportLedgerDecision.Denied);
            // Freeze and verify exact inputs before holding SQL locks; no plaintext persisted.
            var frozen=new List<ImportLedgerInput>(rows.Count);
            var frozenDigests=new List<byte[]>(rows.Count);
            long inputBytes=0,reserved=0;
            for(int i=0;i<rows.Count;i++)
            {
                var row=rows[i];
                if(row==null||row.Ordinal!=i+1||row.ResultReservation<1||row.ResultReservation>AdminStudentImportEnvelopeProtector.MaxCipherBytes||
                    row.Cipher==null||row.Cipher.Length<1||row.Cipher.Length>AdminStudentImportEnvelopeProtector.MaxCipherBytes)
                    return Decision(ImportLedgerDecision.Denied);
                var copy=new ImportLedgerInput(row.Ordinal,row.Cipher,row.ResultReservation);
                if(!AdminStudentImportEnvelopeProtector.TryUnprotect(a.Scope(jobId,copy.Ordinal,ImportEnvelopeKind.Input),copy.Cipher,out var plain))
                    return Decision(ImportLedgerDecision.Denied);
                Array.Clear(plain,0,plain.Length);
                inputBytes+=copy.Cipher.Length; reserved+=copy.Cipher.Length+(long)copy.ResultReservation; frozen.Add(copy);
                frozenDigests.Add(AdminStudentImportEnvelopeProtector.Digest(copy.Cipher));
                if(reserved>MaxJobBytes) return Decision(ImportLedgerDecision.Denied);
            }
            var workbook=(byte[])workbookDigest.Clone();
            return Owned((c,t)=>{
                if(activated&&AdminImportGate.Inside(c,t)!=AdminImportMode.Enabled)return Decision(ImportLedgerDecision.Denied);
                int locked=(int)Scalar(c,t,@"DECLARE @rc int; EXEC @rc=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',
@LockOwner='Transaction',@LockTimeout=3000; SELECT @rc;",P("@resource",BudgetLock));
                if(locked<0||!OwnerCurrent(c,t,a)||!DestinationCurrent(c,t,a)) return Decision(ImportLedgerDecision.Denied);
                var now=(DateTime)Scalar(c,t,"SELECT SYSUTCDATETIME()");
                if(now.Ticks<issuedUtc.Ticks||now.Ticks>=expiresUtc.Ticks)return Decision(ImportLedgerDecision.Denied);
                var existing=ReadJob(c,t,null,a.OwnerId,nonce);
                if(existing!=null)
                    return Matches(existing,a)&&existing.Total==frozen.Count&&Reconciled(c,t,existing.Id)&&AdminStudentImportEnvelopeProtector.SameDigest(existing.Workbook,workbook)
                        ? Decision(ImportLedgerDecision.Existing,existing.Id):Decision(ImportLedgerDecision.Denied);
                using(var cmd=Cmd(c,t,@"SELECT COUNT_BIG(*),COALESCE(SUM(CASE WHEN IsTerminal=0 THEN CONVERT(bigint,1) ELSE 0 END),0),
COALESCE(SUM(ReservedCipherBytes),0),COALESCE(SUM(CASE WHEN OwnerUserId=@owner AND IsTerminal=0 THEN 1 ELSE 0 END),0)
FROM dbo.AdminStudentImportJobs WITH (HOLDLOCK);",P("@owner",a.OwnerId)))
                using(var rd=cmd.ExecuteReader())
                {
                    if(!rd.Read()||rd.GetInt64(0)>=MaxRetained||rd.GetInt64(1)>=MaxActive||rd.GetInt64(2)>MaxGlobalBytes-reserved||rd.GetInt32(3)!=0)
                        return Decision(ImportLedgerDecision.Denied);
                }
                if(Run(c,t,@"DECLARE @now datetime2=SYSUTCDATETIME();
INSERT dbo.AdminStudentImportJobs(JobId,RequestNonce,OwnerUserId,OwnerRole,OwnerSchoolId,DestinationSchoolId,SchoolYear,
WorkbookSha256,SessionSha256,StampSha256,ProtectorVersion,TotalRows,ReservedCipherBytes,InputCipherBytes,CreatedAtUtc,AvailableAtUtc,DeadlineUtc)
VALUES(@id,@nonce,@owner,1,@school,@destination,@year,@workbook,@session,@stamp,1,@total,@reserved,@bytes,@now,@now,DATEADD(hour,24,@now));",
                    P("@id",jobId),P("@nonce",nonce),P("@owner",a.OwnerId),NullableInt("@school",a.OwnerSchoolId),P("@destination",a.DestinationSchoolId),
                    Year("@year",a.SchoolYear),Binary("@workbook",workbook),Binary("@session",a.SessionDigest),Binary("@stamp",a.StampDigest),
                    P("@total",frozen.Count),P("@reserved",reserved),P("@bytes",inputBytes))!=1) throw new InvalidOperationException();
                using(var table=new DataTable())
                {
                    table.Columns.Add("JobId",typeof(Guid));table.Columns.Add("RowOrdinal",typeof(short));
                    table.Columns.Add("InputCipherSha256",typeof(byte[]));table.Columns.Add("ReservedResultBytes",typeof(int));table.Columns.Add("InputCipher",typeof(byte[]));
                    for(int i=0;i<frozen.Count;i++) { var row=frozen[i]; table.Rows.Add(jobId,(short)row.Ordinal,frozenDigests[i],row.ResultReservation,row.Cipher); }
                    using(var bulk=new SqlBulkCopy(c,SqlBulkCopyOptions.CheckConstraints|SqlBulkCopyOptions.KeepNulls,t))
                    {
                        bulk.DestinationTableName="[dbo].[AdminStudentImportRows]";bulk.BulkCopyTimeout=12;
                        foreach(DataColumn col in table.Columns) bulk.ColumnMappings.Add(col.ColumnName,col.ColumnName);
                        bulk.WriteToServer(table);
                    }
                }
                if(!Reconciled(c,t,jobId,initial:true))
                    throw new InvalidOperationException();
                return Decision(ImportLedgerDecision.Accepted,jobId);
            },Decision(ImportLedgerDecision.Unknown));
        }

        internal Guid? Claim(Guid jobId,ImportLedgerAuthority a)
        {
            if(jobId==Guid.Empty||a?.IsValid!=true) return null;
            var token=Guid.NewGuid();
            return Owned<Guid?>((c,t)=>{
                if(!OwnerCurrent(c,t,a)) return null;
                var j=ReadJob(c,t,jobId,a.OwnerId,null);
                if(!Matches(j,a)||j.Terminal||j.Cancel.HasValue||!DestinationCurrent(c,t,a)||!Reconciled(c,t,jobId)) return null;
                int updated=Run(c,t,@"DECLARE @now datetime2=SYSUTCDATETIME();
UPDATE dbo.AdminStudentImportJobs SET State=1,AvailableAtUtc=NULL,LeaseToken=@token,
LeaseUntilUtc=CASE WHEN DATEADD(second,120,@now)<DeadlineUtc THEN DATEADD(second,120,@now) ELSE DeadlineUtc END
WHERE JobId=@id AND IsTerminal=0 AND CancelRequestedAtUtc IS NULL AND DeadlineUtc>@now
AND ((State=0 AND AvailableAtUtc<=@now) OR (State=1 AND LeaseUntilUtc<=@now));",P("@token",token),P("@id",jobId));
                return updated==1?(Guid?)token:null;
            },null);
        }

        private static bool PreparedScope(SqlConnection c,SqlTransaction t,ImportLedgerAuthority a,AppUser user)
        {
            if(user.Role==UserRole.Student)
                return (int)Scalar(c,t,@"SELECT COUNT(*) FROM dbo.Classes WITH (HOLDLOCK) WHERE Id=@class AND SchoolId=@school AND IsActive=1 AND (@year IS NULL OR SchoolYear=@year)",
                    NullableInt("@class",user.ClassId),P("@school",a.DestinationSchoolId),Year("@year",a.SchoolYear))==1;
            return (int)Scalar(c,t,"SELECT COUNT(*) FROM dbo.Subjects WITH (HOLDLOCK) WHERE Id=@subject AND IsActive=1",NullableInt("@subject",user.SubjectId))==1;
        }

        // Read only the exact authenticated pending ciphertext under the live lease.
        // The preparation factory decrypts/validates it and generates account/receipt
        // outside SQL locks; no arbitrary AppUser/result can enter CommitPrepared.
        internal PendingImportRow ReadPending(Guid jobId,Guid lease,ImportLedgerAuthority a,int ordinal)
        {
            if(jobId==Guid.Empty||lease==Guid.Empty||a?.IsValid!=true||ordinal<1||ordinal>1000)return null;
            return Owned<PendingImportRow>((c,t)=>{
                if(!OwnerCurrent(c,t,a))return null;
                var j=ReadJob(c,t,jobId,a.OwnerId,null);
                if(!Matches(j,a)||j.Terminal||j.State!=1||j.Lease!=lease||j.Cancel.HasValue||!DestinationCurrent(c,t,a)||
                    !Reconciled(c,t,jobId))return null;
                using(var cmd=Cmd(c,t,@"SELECT r.InputCipher,r.InputCipherSha256 FROM dbo.AdminStudentImportRows r
JOIN dbo.AdminStudentImportJobs j ON j.JobId=r.JobId WHERE r.JobId=@id AND r.RowOrdinal=@ordinal AND r.Outcome=0
AND j.State=1 AND j.LeaseToken=@lease AND j.LeaseUntilUtc>SYSUTCDATETIME() AND j.DeadlineUtc>SYSUTCDATETIME()
AND j.CancelRequestedAtUtc IS NULL;",P("@id",jobId),P("@ordinal",ordinal),P("@lease",lease)))
                using(var rd=cmd.ExecuteReader())
                {
                    if(!rd.Read()||rd.IsDBNull(0))return null;
                    return new PendingImportRow(jobId,lease,a,ordinal,(byte[])rd[0],(byte[])rd[1]);
                }
            },null);
        }

        // One immutable prepared created-row proof. Source fields are generated
        // exclusively from authenticated canonical pending bytes by the sealed factory.
        internal ImportLedgerDecision CommitPrepared(PreparedImportRow prepared)
        {
            if(prepared==null)return ImportLedgerDecision.Denied;
            var jobId=prepared.JobId;var lease=prepared.Lease;var a=prepared.Authority;var ordinal=prepared.Ordinal;
            var expectedInputDigest=prepared.InputDigest;var user=prepared.Account;var cipher=prepared.ReceiptCipher;
            if(jobId==Guid.Empty||lease==Guid.Empty||a?.IsValid!=true||ordinal<1||ordinal>1000||expectedInputDigest?.Length!=32||
                cipher==null||cipher.Length<1||cipher.Length>AdminStudentImportEnvelopeProtector.MaxCipherBytes||
                user==null||user.SchoolId!=a.DestinationSchoolId||!user.IsActive)return ImportLedgerDecision.Denied;
            return Owned((c,t)=>{
                if(!OwnerCurrent(c,t,a)) return ImportLedgerDecision.Denied;
                var j=ReadJob(c,t,jobId,a.OwnerId,null);
                if(!Matches(j,a)||j.Terminal||j.State!=1||j.Lease!=lease||j.Cancel.HasValue||!DestinationCurrent(c,t,a)||!PreparedScope(c,t,a,user))
                    return ImportLedgerDecision.Denied;
                if((int)Scalar(c,t,"SELECT COUNT(*) FROM dbo.AdminStudentImportJobs WHERE JobId=@id AND LeaseToken=@lease AND LeaseUntilUtc>SYSUTCDATETIME() AND DeadlineUtc>SYSUTCDATETIME()",P("@id",jobId),P("@lease",lease))!=1)
                    return ImportLedgerDecision.Denied;
                int inputLength, reservation, outcome;byte[] digest;
                using(var cmd=Cmd(c,t,@"SELECT Outcome,InputCipherSha256,ReservedResultBytes,CONVERT(int,COALESCE(DATALENGTH(InputCipher),0))
FROM dbo.AdminStudentImportRows WITH (UPDLOCK,HOLDLOCK) WHERE JobId=@id AND RowOrdinal=@ordinal",P("@id",jobId),P("@ordinal",ordinal)))
                using(var rd=cmd.ExecuteReader())
                {
                    if(!rd.Read()) return ImportLedgerDecision.Denied;
                    outcome=rd.GetByte(0);digest=(byte[])rd[1];reservation=rd.GetInt32(2);inputLength=rd.GetInt32(3);
                }
                if(!AdminStudentImportEnvelopeProtector.SameDigest(digest,expectedInputDigest)) return ImportLedgerDecision.Denied;
                if(outcome==1) return Reconciled(c,t,jobId)?ImportLedgerDecision.Existing:ImportLedgerDecision.Unknown; // exact receipt is authoritative; never repeat insert
                if(!Reconciled(c,t,jobId)||outcome!=0||inputLength<1||inputLength>j.InputBytes||cipher.Length>reservation||
                    j.InputBytes-inputLength+j.ResultBytes+cipher.Length>j.Reserved||j.Processed>=j.Total)
                    return ImportLedgerDecision.Denied;
                // Existing account creation columns/semantics. Exact account identity is
                // returned inside the caller transaction and tied to the encrypted receipt.
                int userId=(int)Scalar(c,t,@"DECLARE @ids TABLE(Id int NOT NULL);
INSERT dbo.Users(Username,PasswordHash,FullName,Email,Role,SchoolId,ClassId,SubjectId,SecurityStamp,
IsActive,CreatedAt,GoogleLinkPromptHandled,ActivationCodeHash)
OUTPUT INSERTED.Id INTO @ids VALUES(@username,@password,@name,@email,@role,@school,@class,@subject,@stamp,1,@created,@prompt,@activation);
SELECT Id FROM @ids;",
                    P("@username",user.Username),P("@password",user.PasswordHash),P("@name",user.FullName),P("@email",user.Email),P("@role",(int)user.Role),
                    NullableInt("@school",user.SchoolId),NullableInt("@class",user.ClassId),NullableInt("@subject",user.SubjectId),
                    P("@stamp",user.SecurityStamp),P("@created",user.CreatedAt),P("@prompt",user.GoogleLinkPromptHandled),P("@activation",user.ActivationCodeHash));
                if(userId<=0||Run(c,t,@"UPDATE dbo.AdminStudentImportRows SET Outcome=1,InputCipher=NULL,ResultCipher=@cipher,CreatedUserId=@user,CompletedAtUtc=SYSUTCDATETIME()
WHERE JobId=@id AND RowOrdinal=@ordinal AND Outcome=0 AND InputCipherSha256=@digest;",
                    Binary("@cipher",cipher),P("@user",userId),P("@id",jobId),P("@ordinal",ordinal),Binary("@digest",expectedInputDigest))!=1)
                    throw new InvalidOperationException();
                if(Run(c,t,@"DECLARE @now datetime2=SYSUTCDATETIME();
UPDATE dbo.AdminStudentImportJobs SET ProcessedRows=ProcessedRows+1,CreatedRows=CreatedRows+1,InputCipherBytes=InputCipherBytes-@input,
ResultCipherBytes=ResultCipherBytes+@result,
State=CASE WHEN ProcessedRows+1=TotalRows THEN 2 ELSE State END,
IsTerminal=CASE WHEN ProcessedRows+1=TotalRows THEN 1 ELSE IsTerminal END,
LeaseToken=CASE WHEN ProcessedRows+1=TotalRows THEN NULL ELSE LeaseToken END,
LeaseUntilUtc=CASE WHEN ProcessedRows+1=TotalRows THEN NULL ELSE LeaseUntilUtc END,
CompletedAtUtc=CASE WHEN ProcessedRows+1=TotalRows THEN @now ELSE NULL END,
ReceiptExpiresAtUtc=CASE WHEN ProcessedRows+1=TotalRows THEN DATEADD(minute,30,@now) ELSE NULL END,
MetadataExpiresAtUtc=CASE WHEN ProcessedRows+1=TotalRows THEN DATEADD(day,7,@now) ELSE NULL END,
ReasonCode=CASE WHEN ProcessedRows+1=TotalRows THEN 'completed' ELSE NULL END
WHERE JobId=@id AND State=1 AND LeaseToken=@lease AND LeaseUntilUtc>@now AND DeadlineUtc>@now AND CancelRequestedAtUtc IS NULL
AND ProcessedRows=@processed AND InputCipherBytes>=@input AND InputCipherBytes-@input+ResultCipherBytes+@result<=ReservedCipherBytes;",
                    P("@input",inputLength),P("@result",cipher.Length),P("@id",jobId),P("@lease",lease),P("@processed",j.Processed))!=1)
                    throw new InvalidOperationException(); // account and receipt roll back together
                if(!Reconciled(c,t,jobId)) throw new InvalidOperationException();
                return ImportLedgerDecision.Accepted;
            },ImportLedgerDecision.Unknown);
        }

        internal ImportLedgerReceipt ReadReceipt(Guid jobId,ImportLedgerAuthority a,int ordinal)
        {
            if(jobId==Guid.Empty||a?.IsValid!=true||ordinal<1||ordinal>1000) return null;
            var receipt=Owned<ImportLedgerReceipt>((c,t)=>{
                if(!OwnerCurrent(c,t,a)||!DestinationCurrent(c,t,a)) return null;
                var j=ReadJob(c,t,jobId,a.OwnerId,null);
                if(!Matches(j,a)||!j.Terminal||!Reconciled(c,t,jobId)) return null;
                using(var cmd=Cmd(c,t,@"SELECT r.CreatedUserId,r.ResultCipher FROM dbo.AdminStudentImportRows r
JOIN dbo.AdminStudentImportJobs j ON j.JobId=r.JobId WHERE r.JobId=@id AND r.RowOrdinal=@ordinal AND r.Outcome=1
AND r.ResultCipher IS NOT NULL AND j.PurgedAtUtc IS NULL AND j.ReceiptExpiresAtUtc>SYSUTCDATETIME();",P("@id",jobId),P("@ordinal",ordinal)))
                using(var rd=cmd.ExecuteReader())
                {
                    if(!rd.Read()) return null;
                    return new ImportLedgerReceipt{CreatedUserId=rd.GetInt32(0),Cipher=(byte[])rd[1]};
                }
            },null);
            if(receipt==null||!AdminStudentImportEnvelopeProtector.TryUnprotect(a.Scope(jobId,ordinal,ImportEnvelopeKind.Result),receipt.Cipher,out var plain)) return null;
            Array.Clear(plain,0,plain.Length);
            return receipt;
        }
    }
}
