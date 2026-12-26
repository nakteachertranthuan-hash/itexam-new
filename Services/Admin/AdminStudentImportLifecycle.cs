using System;
using System.Data;
using System.Data.SqlClient;

namespace itexam_v2.Services.Admin
{
    internal enum ImportStopReason { Cancelled, OwnerRevoked, Deadline, ProtectorHold, ScopeHold, FaultHold }

    internal sealed partial class AdminStudentImportLedgerStore
    {
        internal bool RenewLease(Guid jobId,Guid lease,ImportLedgerAuthority a)
        {
            if(jobId==Guid.Empty||lease==Guid.Empty||a?.IsValid!=true)return false;
            return Owned((c,t)=>{
                if(!OwnerCurrent(c,t,a))return false;
                var j=ReadJob(c,t,jobId,a.OwnerId,null);
                if(!Matches(j,a)||j.Terminal||j.State!=1||j.Lease!=lease||j.Cancel.HasValue||!DestinationCurrent(c,t,a)||!Reconciled(c,t,jobId))return false;
                return Run(c,t,@"DECLARE @now datetime2=SYSUTCDATETIME();
UPDATE dbo.AdminStudentImportJobs SET LeaseUntilUtc=CASE WHEN DATEADD(second,120,@now)<DeadlineUtc THEN DATEADD(second,120,@now) ELSE DeadlineUtc END
WHERE JobId=@id AND State=1 AND LeaseToken=@lease AND LeaseUntilUtc>@now AND DeadlineUtc>@now AND CancelRequestedAtUtc IS NULL;",
                    P("@id",jobId),P("@lease",lease))==1;
            },false);
        }

        // Dormant explicit cancel primitive for a future CSRF protected endpoint.
        // Current owner/session/stamp required; no account undo or immediate
        // deletion. Owner->job order serializes with a committed batch.
        internal bool RequestCancel(Guid jobId,ImportLedgerAuthority a)
        {
            if(jobId==Guid.Empty||a?.IsValid!=true)return false;
            return Owned((c,t)=>{
                if(!OwnerCurrent(c,t,a))return false;
                var j=ReadJob(c,t,jobId,a.OwnerId,null);
                if(!Matches(j,a)||j.Terminal||!DestinationCurrent(c,t,a)||!Reconciled(c,t,jobId))return false;
                return Run(c,t,@"UPDATE dbo.AdminStudentImportJobs SET CancelRequestedAtUtc=COALESCE(CancelRequestedAtUtc,SYSUTCDATETIME())
WHERE JobId=@id AND IsTerminal=0;",P("@id",jobId))==1;
            },false);
        }

        // Maintenance may stop cancelled/revoked/deadline/scope-invalid pending
        // rows after an expired/no lease; a live exact claimant is required for
        // protector/fault HOLD. No stale worker can stop a successor's lease.
        internal bool StopPending(Guid jobId,Guid? lease,ImportLedgerAuthority a,ImportStopReason reason)
        {
            if(jobId==Guid.Empty||a?.IsValid!=true||lease==Guid.Empty)return false;
            return Owned((c,t)=>{
                bool owner=OwnerCurrent(c,t,a);
                var j=ReadJob(c,t,jobId,a.OwnerId,null);
                if(!Matches(j,a)||j.Terminal||!Reconciled(c,t,jobId))return false;
                var now=(DateTime)Scalar(c,t,"SELECT SYSUTCDATETIME()");
                bool live=j.State==1&&j.LeaseUntil.HasValue&&j.LeaseUntil.Value>now;
                if(live?(!lease.HasValue||j.Lease!=lease):lease.HasValue)return false;
                int state;string code;
                switch(reason)
                {
                    case ImportStopReason.Cancelled:if(!j.Cancel.HasValue)return false;state=3;code="cancelled";break;
                    case ImportStopReason.OwnerRevoked:if(owner)return false;state=4;code="owner-revoked";break;
                    case ImportStopReason.Deadline:if(j.Deadline>now)return false;state=5;code="deadline";break;
                    case ImportStopReason.ScopeHold:if(DestinationCurrent(c,t,a))return false;state=4;code="scope-hold";break;
                    case ImportStopReason.ProtectorHold:if(!live)return false;state=6;code="protector-hold";break;
                    case ImportStopReason.FaultHold:if(!live)return false;state=7;code="fault-hold";break;
                    default:return false;
                }
                return StopLocked(c,t,j,now,live,state,code);
            },false);
        }

        // Exact same terminal transition shared by proven current scope hold.
        private static bool StopLocked(SqlConnection c,SqlTransaction t,Job j,DateTime now,bool live,int state,string code)
        {
            int stopped=j.Total-j.Processed;
            if(Run(c,t,@"UPDATE dbo.AdminStudentImportRows SET Outcome=3,InputCipher=NULL,CompletedAtUtc=@now
WHERE JobId=@id AND Outcome=0;",new SqlParameter("@now",SqlDbType.DateTime2){Scale=7,Value=now},P("@id",j.Id))!=stopped)
                throw new InvalidOperationException();
            if(Run(c,t,@"UPDATE dbo.AdminStudentImportJobs SET State=@state,IsTerminal=1,StoppedRows=@stopped,
InputCipherBytes=0,AvailableAtUtc=NULL,LeaseToken=NULL,LeaseUntilUtc=NULL,CompletedAtUtc=@now,ReceiptExpiresAtUtc=DATEADD(minute,30,@now),
MetadataExpiresAtUtc=DATEADD(day,7,@now),ReasonCode=@reason
WHERE JobId=@id AND IsTerminal=0 AND ProcessedRows=@processed AND ((LeaseToken IS NULL AND @lease IS NULL) OR LeaseToken=@lease)
AND (@live=0 OR LeaseUntilUtc>SYSUTCDATETIME());",
                P("@state",state),P("@stopped",stopped),new SqlParameter("@now",SqlDbType.DateTime2){Scale=7,Value=now},P("@reason",code),
                P("@id",j.Id),P("@processed",j.Processed),new SqlParameter("@lease",SqlDbType.UniqueIdentifier){Value=(object)j.Lease??DBNull.Value},P("@live",live?1:0))!=1||
                !Reconciled(c,t,j.Id))throw new InvalidOperationException();
            return true;
        }

        private static bool BudgetHeld(SqlConnection c,SqlTransaction t) =>
            (int)Scalar(c,t,@"DECLARE @rc int; EXEC @rc=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=3000;SELECT @rc;",
                P("@resource",BudgetLock))>=0;

        // Maintenance-only fixed operations, no public status/download or account
        // access. Budget->terminal job lock, exact retention predicate and all-row
        // reconciliation. Never delete an active or unpurged import.
        internal bool PurgeExpiredReceipt(Guid jobId)
        {
            if(jobId==Guid.Empty)return false;
            return Owned((c,t)=>{
                if(!BudgetHeld(c,t))return false;
                int? expected;
                using(var cmd=Cmd(c,t,@"SELECT CreatedRows+ErrorRows FROM dbo.AdminStudentImportJobs WITH (UPDLOCK,HOLDLOCK)
WHERE JobId=@id AND IsTerminal=1 AND PurgedAtUtc IS NULL AND ReceiptExpiresAtUtc<=SYSUTCDATETIME();",P("@id",jobId)))
                {var v=cmd.ExecuteScalar();expected=v==null?(int?)null:(int)v;}
                if(!expected.HasValue||!Reconciled(c,t,jobId))return false;
                if(Run(c,t,@"UPDATE dbo.AdminStudentImportRows SET ResultCipher=NULL,ReceiptPurgedAtUtc=SYSUTCDATETIME()
WHERE JobId=@id AND Outcome IN(1,2) AND ResultCipher IS NOT NULL AND ReceiptPurgedAtUtc IS NULL;",P("@id",jobId))!=expected.Value)
                    throw new InvalidOperationException();
                if(Run(c,t,@"UPDATE dbo.AdminStudentImportJobs SET ResultCipherBytes=0,ReservedCipherBytes=0,PurgedAtUtc=SYSUTCDATETIME()
WHERE JobId=@id AND IsTerminal=1 AND PurgedAtUtc IS NULL AND ReceiptExpiresAtUtc<=SYSUTCDATETIME()
AND NOT EXISTS(SELECT 1 FROM dbo.AdminStudentImportRows WHERE JobId=@id AND (InputCipher IS NOT NULL OR ResultCipher IS NOT NULL));",P("@id",jobId))!=1||
                    !Reconciled(c,t,jobId))throw new InvalidOperationException();
                return true;
            },false);
        }
        internal bool DeleteExpiredMetadata(Guid jobId)
        {
            if(jobId==Guid.Empty)return false;
            return Owned((c,t)=>{
                if(!BudgetHeld(c,t))return false;
                object expected=Scalar(c,t,@"SELECT TotalRows FROM dbo.AdminStudentImportJobs WITH (UPDLOCK,HOLDLOCK)
WHERE JobId=@id AND IsTerminal=1 AND PurgedAtUtc IS NOT NULL AND MetadataExpiresAtUtc<=SYSUTCDATETIME()
AND InputCipherBytes=0 AND ResultCipherBytes=0 AND ReservedCipherBytes=0;",P("@id",jobId));
                if(expected==null||!Reconciled(c,t,jobId))return false;
                if(Run(c,t,@"DELETE dbo.AdminStudentImportRows WHERE JobId=@id AND InputCipher IS NULL AND ResultCipher IS NULL AND Outcome<>0;",P("@id",jobId))!=(int)expected)
                    throw new InvalidOperationException();
                if(Run(c,t,@"DELETE dbo.AdminStudentImportJobs WHERE JobId=@id AND IsTerminal=1 AND PurgedAtUtc IS NOT NULL AND MetadataExpiresAtUtc<=SYSUTCDATETIME();",P("@id",jobId))!=1)
                    throw new InvalidOperationException();
                return true;
            },false);
        }

        internal byte[] ReadErrorReceipt(Guid jobId,ImportLedgerAuthority a,int ordinal)
        {
            if(jobId==Guid.Empty||a?.IsValid!=true||ordinal<1||ordinal>1000)return null;
            byte[] receipt=Owned<byte[]>((c,t)=>{
                if(!OwnerCurrent(c,t,a)||!DestinationCurrent(c,t,a))return null;
                var j=ReadJob(c,t,jobId,a.OwnerId,null);
                if(!Matches(j,a)||!j.Terminal||!Reconciled(c,t,jobId))return null;
                return Scalar(c,t,@"SELECT r.ResultCipher FROM dbo.AdminStudentImportRows r JOIN dbo.AdminStudentImportJobs j ON j.JobId=r.JobId
WHERE r.JobId=@id AND r.RowOrdinal=@ordinal AND r.Outcome=2 AND r.CreatedUserId IS NULL AND r.ResultCipher IS NOT NULL
AND j.PurgedAtUtc IS NULL AND j.ReceiptExpiresAtUtc>SYSUTCDATETIME();",P("@id",jobId),P("@ordinal",ordinal)) as byte[];
            },null);
            if(receipt==null||!AdminStudentImportEnvelopeProtector.TryUnprotect(a.Scope(jobId,ordinal,ImportEnvelopeKind.Result),receipt,out var plain))return null;
            Array.Clear(plain,0,plain.Length);return receipt;
        }
    }
}
