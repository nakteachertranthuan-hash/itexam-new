using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Data.SqlClient;
using System.Linq;
using itexam_v2.Models.Entities;

namespace itexam_v2.Services.Admin
{
    internal sealed partial class AdminStudentImportLedgerStore
    {
        internal enum KnownFailure { UsernameExists, EmailUnavailable, Constraint }
        private static readonly object FailureSeal=new object();
        internal sealed class KnownFailureProof
        {
            private readonly PendingImportRow _pending;
            internal KnownFailure Reason{get;private set;}
            internal KnownFailureProof(object seal,PendingImportRow pending,KnownFailure reason)
            {
                if(!ReferenceEquals(seal,FailureSeal)||pending==null)throw new InvalidOperationException();
                _pending=pending;Reason=reason;
            }
            internal bool Matches(PendingImportRow pending)=>ReferenceEquals(_pending,pending);
        }
        private static KnownFailureProof ProveFailure(PendingImportRow p,KnownFailure reason)=>new KnownFailureProof(FailureSeal,p,reason);

        internal IReadOnlyList<PendingImportRow> ReadPendingBatch(Guid jobId,Guid lease,ImportLedgerAuthority a)
        {
            if(jobId==Guid.Empty||lease==Guid.Empty||a?.IsValid!=true)return null;
            return Owned<IReadOnlyList<PendingImportRow>>((c,t)=>{
                if(!OwnerCurrent(c,t,a))return null;
                var j=ReadJob(c,t,jobId,a.OwnerId,null);
                if(!Matches(j,a)||j.Terminal||j.State!=1||j.Lease!=lease||j.Cancel.HasValue||!DestinationCurrent(c,t,a)||!Reconciled(c,t,jobId))return null;
                var rows=new List<PendingImportRow>();
                using(var cmd=Cmd(c,t,@"SELECT TOP(@take) r.RowOrdinal,r.InputCipher,r.InputCipherSha256 FROM dbo.AdminStudentImportRows r
JOIN dbo.AdminStudentImportJobs j ON j.JobId=r.JobId WHERE r.JobId=@id AND r.Outcome=0 AND j.State=1 AND j.LeaseToken=@lease
AND j.LeaseUntilUtc>SYSUTCDATETIME() AND j.DeadlineUtc>SYSUTCDATETIME() AND j.CancelRequestedAtUtc IS NULL ORDER BY r.RowOrdinal;",
                    P("@take",AdminUserImportService.BatchSize),P("@id",jobId),P("@lease",lease)))
                using(var rd=cmd.ExecuteReader())
                    while(rd.Read())rows.Add(new PendingImportRow(jobId,lease,a,rd.GetInt16(0),(byte[])rd[1],(byte[])rd[2]));
                return rows.AsReadOnly();
            },null);
        }

        // Five bounded rounds of existing email candidate availability checks
        // outside SQL transaction. No external/provider work or caller email.
        internal PreparedImportBatch PreparePendingBatch(Guid jobId,Guid lease,ImportLedgerAuthority a)
        {
            var pending=ReadPendingBatch(jobId,lease,a);
            if(!PreparedImportBatch.TryCreate(pending,out var batch))return null;
            try
            {
                var items=batch.Items.ToArray();
                var unassigned=Enumerable.Range(0,items.Length).Where(i=>items[i].Created!=null).ToList();
                var reserved=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for(int attempt=0;attempt<5&&unassigned.Count>0;attempt++)
                {
                    var candidates=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
                    var retry=new List<int>();
                    foreach(int i in unassigned)
                    {
                        string email=items[i].Created.Account.Email;
                        if(reserved.Add(email))candidates.Add(email,i);else retry.Add(i);
                    }
                    if(candidates.Count>0)
                    {
                        string[] emails=candidates.Keys.ToArray();
                        var taken=new HashSet<string>(_db.Users.AsNoTracking().Where(u=>emails.Contains(u.Email)).Select(u=>u.Email).ToList(),
                            StringComparer.OrdinalIgnoreCase);
                        foreach(var pair in candidates)if(taken.Contains(pair.Key))retry.Add(pair.Value);
                    }
                    unassigned=retry;
                    if(attempt<4)foreach(int i in retry)items[i]=items[i].RotateGeneratedEmail();
                }
                foreach(int i in unassigned)
                {
                    if(!items[i].TryKnownError(ProveFailure(items[i].Pending,KnownFailure.EmailUnavailable),out var error))return null;
                    items[i]=error;
                }
                return batch.ReplaceItems(items);
            }
            catch(Exception){return null;} // no account/email/error content in exception output
        }

        private static ImportBatchResult BR(ImportBatchDecision d,ImportBatchConstraint c=ImportBatchConstraint.None)=>new ImportBatchResult(d,c);
        // Explicit rollback confirmation only classifies known user INSERT constraint errors.
        // If commit was attempted, rollback failed, or another SQL/provider failure occurred,
        // outcome is Unknown and absolutely no automatic row retry/fallback is authorized.
        private ImportBatchResult OwnedBatch(Func<SqlConnection,SqlTransaction,Action<bool>,ImportBatchResult> op)
        {
            var c=_db.Database.Connection as SqlConnection;SqlTransaction tx=null;bool userConstraintStage=false,committing=false;
            if(c==null||c.State!=ConnectionState.Closed||_db.Database.CurrentTransaction!=null||
                System.Transactions.Transaction.Current!=null)return BR(ImportBatchDecision.Unknown);
            try
            {
                c.Open();tx=c.BeginTransaction(IsolationLevel.ReadCommitted);
                var result=op(c,tx,v=>userConstraintStage=v);
                committing=true;tx.Commit();return result;
            }
            catch(SqlException ex)
            {
                int[] codes=ex.Errors.Cast<SqlError>().Select(e=>e.Number).Distinct().ToArray();
                bool unique=codes.Contains(2601)||codes.Contains(2627),fk=codes.Contains(547);
                bool known=!committing&&userConstraintStage&&(unique||fk)&&codes.All(x=>x==2601||x==2627||x==547||x==3621);
                bool rolled=false;
                try{if(tx!=null){tx.Rollback();rolled=true;}}catch(Exception){}
                if(known&&rolled)return BR(ImportBatchDecision.ConstraintRolledBack,fk?ImportBatchConstraint.ForeignKey:ImportBatchConstraint.Unique);
                return BR(ImportBatchDecision.Unknown);
            }
            catch(Exception)
            {
                try{if(tx!=null)tx.Rollback();}catch(Exception){}
                return BR(ImportBatchDecision.Unknown);
            }
            finally
            {
                try{tx?.Dispose();}catch(Exception){}
                try{if(c.State!=ConnectionState.Closed)c.Close();}catch(Exception){}
            }
        }

        internal ImportBatchResult CommitBatch(PreparedImportBatch batch)
        {
            if(batch==null||batch.Items.Count<1||batch.Items.Count>AdminUserImportService.BatchSize)return BR(ImportBatchDecision.Denied);
            var a=batch.Authority;var jobId=batch.JobId;var lease=batch.Lease;
            return OwnedBatch((c,t,stage)=>{
                if(!OwnerCurrent(c,t,a))return BR(ImportBatchDecision.Denied);
                var j=ReadJob(c,t,jobId,a.OwnerId,null);
                if(!Matches(j,a)||j.Terminal||j.State!=1||j.Lease!=lease||j.Cancel.HasValue||!DestinationCurrent(c,t,a)||!Reconciled(c,t,jobId))
                    return BR(ImportBatchDecision.Denied);
                if((int)Scalar(c,t,"SELECT COUNT(*) FROM dbo.AdminStudentImportJobs WHERE JobId=@id AND LeaseToken=@lease AND LeaseUntilUtc>SYSUTCDATETIME() AND DeadlineUtc>SYSUTCDATETIME()",P("@id",jobId),P("@lease",lease))!=1)
                    return BR(ImportBatchDecision.Denied);
                long inputBytes=0,resultBytes=0;int existing=0,created=0,errors=0;
                var accounts=new Dictionary<string,ImportBatchItem>(StringComparer.Ordinal);
                foreach(var item in batch.Items)
                {
                    var pending=item.Pending;byte[] digest;int outcome,reservation,length;
                    using(var cmd=Cmd(c,t,@"SELECT Outcome,InputCipherSha256,ReservedResultBytes,CONVERT(int,COALESCE(DATALENGTH(InputCipher),0))
FROM dbo.AdminStudentImportRows WITH (UPDLOCK,HOLDLOCK) WHERE JobId=@id AND RowOrdinal=@ordinal;",P("@id",jobId),P("@ordinal",item.Ordinal)))
                    using(var rd=cmd.ExecuteReader())
                    {
                        if(!rd.Read())return BR(ImportBatchDecision.Denied);
                        outcome=rd.GetByte(0);digest=(byte[])rd[1];reservation=rd.GetInt32(2);length=rd.GetInt32(3);
                    }
                    if(!AdminStudentImportEnvelopeProtector.SameDigest(digest,pending.Digest))return BR(ImportBatchDecision.Denied);
                    if(outcome==1||outcome==2){existing++;continue;}
                    if(outcome!=0||length<1||item.ReceiptCipher.Length<1||item.ReceiptCipher.Length>reservation)return BR(ImportBatchDecision.Denied);
                    inputBytes+=length;resultBytes+=item.ReceiptCipher.Length;
                    if(item.Created!=null)
                    {
                        var user=item.Created.Account;
                        if(!PreparedScope(c,t,a,user)||accounts.ContainsKey(user.SecurityStamp))return BR(ImportBatchDecision.Denied);
                        accounts.Add(user.SecurityStamp,item);created++;
                    }
                    else errors++;
                }
                if(existing==batch.Items.Count)return BR(ImportBatchDecision.Existing);
                if(existing!=0||j.Processed+batch.Items.Count>j.Total||inputBytes>j.InputBytes||
                    j.InputBytes-inputBytes+j.ResultBytes+resultBytes>j.Reserved)return BR(ImportBatchDecision.Denied);
                var ids=new Dictionary<string,int>(StringComparer.Ordinal);
                if(accounts.Count>0)
                {
                    Run(c,t,@"CREATE TABLE #ImportBatchStage(Ordinal smallint NOT NULL PRIMARY KEY,
Username nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL,PasswordHash nvarchar(500) NOT NULL,FullName nvarchar(150) NOT NULL,
Email nvarchar(150) COLLATE DATABASE_DEFAULT NOT NULL,Role int NOT NULL,SchoolId int NOT NULL,ClassId int NULL,SubjectId int NULL,
SecurityStamp varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL UNIQUE,IsActive bit NOT NULL,CreatedAt datetime NOT NULL,
GoogleLinkPromptHandled bit NOT NULL,ActivationCodeHash varchar(200) NOT NULL);
CREATE TABLE #ImportBatchCreated(Id int NOT NULL PRIMARY KEY,SecurityStamp varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL UNIQUE);");
                    using(var data=new DataTable())
                    {
                        data.Columns.Add("Ordinal",typeof(short));data.Columns.Add("Username",typeof(string));data.Columns.Add("PasswordHash",typeof(string));
                        data.Columns.Add("FullName",typeof(string));data.Columns.Add("Email",typeof(string));data.Columns.Add("Role",typeof(int));
                        data.Columns.Add("SchoolId",typeof(int));data.Columns.Add("ClassId",typeof(int));data.Columns.Add("SubjectId",typeof(int));
                        data.Columns.Add("SecurityStamp",typeof(string));data.Columns.Add("IsActive",typeof(bool));data.Columns.Add("CreatedAt",typeof(DateTime));
                        data.Columns.Add("GoogleLinkPromptHandled",typeof(bool));data.Columns.Add("ActivationCodeHash",typeof(string));
                        foreach(var pair in accounts)
                        {
                            var u=pair.Value.Created.Account;
                            data.Rows.Add((short)pair.Value.Ordinal,u.Username,u.PasswordHash,u.FullName,u.Email,(int)u.Role,u.SchoolId,
                                (object)u.ClassId??DBNull.Value,(object)u.SubjectId??DBNull.Value,u.SecurityStamp,u.IsActive,u.CreatedAt,u.GoogleLinkPromptHandled,u.ActivationCodeHash);
                        }
                        using(var bulk=new SqlBulkCopy(c,SqlBulkCopyOptions.CheckConstraints|SqlBulkCopyOptions.KeepNulls,t))
                        {
                            bulk.DestinationTableName="#ImportBatchStage";bulk.BulkCopyTimeout=12;
                            foreach(DataColumn col in data.Columns)bulk.ColumnMappings.Add(col.ColumnName,col.ColumnName);
                            bulk.WriteToServer(data);
                        }
                    }
                    stage(true); // only actual user INSERT may qualify for known constraint fallback
                    Run(c,t,@"INSERT dbo.Users(Username,PasswordHash,FullName,Email,Role,SchoolId,ClassId,SubjectId,SecurityStamp,
IsActive,CreatedAt,GoogleLinkPromptHandled,ActivationCodeHash)
OUTPUT INSERTED.Id,INSERTED.SecurityStamp INTO #ImportBatchCreated(Id,SecurityStamp)
SELECT Username,PasswordHash,FullName,Email,Role,SchoolId,ClassId,SubjectId,SecurityStamp,IsActive,CreatedAt,GoogleLinkPromptHandled,ActivationCodeHash
FROM #ImportBatchStage;");
                    stage(false);
                    using(var cmd=Cmd(c,t,"SELECT Id,SecurityStamp FROM #ImportBatchCreated;"))
                    using(var rd=cmd.ExecuteReader())
                    {
                        while(rd.Read())
                        {
                            int id=rd.GetInt32(0);string stamp=rd.GetString(1);
                            if(id<=0||!accounts.ContainsKey(stamp)||ids.ContainsKey(stamp))throw new InvalidOperationException();
                            ids.Add(stamp,id);
                        }
                    }
                    if(ids.Count!=accounts.Count)throw new InvalidOperationException();
                    Run(c,t,"DROP TABLE #ImportBatchCreated; DROP TABLE #ImportBatchStage;");
                }
                foreach(var item in batch.Items)
                {
                    int? userId=item.Created!=null?(int?)ids[item.Created.Account.SecurityStamp]:null;
                    if(Run(c,t,@"UPDATE dbo.AdminStudentImportRows SET Outcome=@outcome,InputCipher=NULL,ResultCipher=@cipher,
CreatedUserId=@user,CompletedAtUtc=SYSUTCDATETIME() WHERE JobId=@id AND RowOrdinal=@ordinal AND Outcome=0 AND InputCipherSha256=@digest;",
                        P("@outcome",userId.HasValue?1:2),Binary("@cipher",item.ReceiptCipher),NullableInt("@user",userId),P("@id",jobId),
                        P("@ordinal",item.Ordinal),Binary("@digest",item.Pending.Digest))!=1)throw new InvalidOperationException();
                }
                if(Run(c,t,@"DECLARE @now datetime2=SYSUTCDATETIME();
UPDATE dbo.AdminStudentImportJobs SET ProcessedRows=ProcessedRows+@count,CreatedRows=CreatedRows+@created,ErrorRows=ErrorRows+@errors,
InputCipherBytes=InputCipherBytes-@input,ResultCipherBytes=ResultCipherBytes+@result,
State=CASE WHEN ProcessedRows+@count=TotalRows THEN 2 ELSE State END,IsTerminal=CASE WHEN ProcessedRows+@count=TotalRows THEN 1 ELSE IsTerminal END,
LeaseToken=CASE WHEN ProcessedRows+@count=TotalRows THEN NULL ELSE LeaseToken END,LeaseUntilUtc=CASE WHEN ProcessedRows+@count=TotalRows THEN NULL ELSE LeaseUntilUtc END,
CompletedAtUtc=CASE WHEN ProcessedRows+@count=TotalRows THEN @now ELSE NULL END,
ReceiptExpiresAtUtc=CASE WHEN ProcessedRows+@count=TotalRows THEN DATEADD(minute,30,@now) ELSE NULL END,
MetadataExpiresAtUtc=CASE WHEN ProcessedRows+@count=TotalRows THEN DATEADD(day,7,@now) ELSE NULL END,
ReasonCode=CASE WHEN ProcessedRows+@count=TotalRows THEN 'completed' ELSE NULL END
WHERE JobId=@id AND State=1 AND LeaseToken=@lease AND LeaseUntilUtc>@now AND DeadlineUtc>@now AND CancelRequestedAtUtc IS NULL
AND ProcessedRows=@processed AND InputCipherBytes>=@input AND InputCipherBytes-@input+ResultCipherBytes+@result<=ReservedCipherBytes;",
                    P("@count",batch.Items.Count),P("@created",created),P("@errors",errors),P("@input",inputBytes),P("@result",resultBytes),
                    P("@id",jobId),P("@lease",lease),P("@processed",j.Processed))!=1||!Reconciled(c,t,jobId))throw new InvalidOperationException();
                return BR(ImportBatchDecision.Accepted);
            });
        }

        // Existing fallback pattern: only a confirmed whole SQL rollback permits
        // row-by-row retry. No path retries Unknown. Every individual commit
        // reacquires current owner/job/scope/lease and exact pending digest.
        internal ImportBatchResult CommitBatchWithKnownFallback(PreparedImportBatch batch)
        {
            var first=CommitBatch(batch);
            if(first.Decision!=ImportBatchDecision.ConstraintRolledBack)return first;
            foreach(var original in batch.Items)
            {
                var item=original;bool done=false;
                for(int attempt=0;attempt<5;attempt++)
                {
                    var outcome=CommitBatch(batch.Single(item));
                    if(outcome.Decision==ImportBatchDecision.Accepted||outcome.Decision==ImportBatchDecision.Existing){done=true;break;}
                    if(outcome.Decision!=ImportBatchDecision.ConstraintRolledBack||item.Created==null)return outcome;
                    KnownFailure? failure=null;
                    if(outcome.Constraint==ImportBatchConstraint.ForeignKey)failure=KnownFailure.Constraint;
                    else
                    {
                        var u=item.Created.Account;string username=u.Username,email=u.Email;
                        try
                        {
                            if(_db.Users.AsNoTracking().Any(x=>x.Username==username))failure=KnownFailure.UsernameExists;
                            else if(!_db.Users.AsNoTracking().Any(x=>x.Email==email))return BR(ImportBatchDecision.Unknown);
                            else if(attempt==4)failure=KnownFailure.EmailUnavailable;
                        }
                        catch(Exception){return BR(ImportBatchDecision.Unknown);}
                    }
                    if(failure.HasValue)
                    {
                        if(!item.TryKnownError(ProveFailure(item.Pending,failure.Value),out var error))return BR(ImportBatchDecision.Unknown);
                        var errorResult=CommitBatch(batch.Single(error));
                        if(errorResult.Decision!=ImportBatchDecision.Accepted&&errorResult.Decision!=ImportBatchDecision.Existing)return errorResult;
                        done=true;break;
                    }
                    item=item.RotateGeneratedEmail();
                }
                if(!done)return BR(ImportBatchDecision.Unknown);
            }
            return BR(ImportBatchDecision.Accepted);
        }
    }
}
