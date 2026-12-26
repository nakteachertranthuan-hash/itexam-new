using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using itexam_v2.Data;

namespace itexam_v2.Services.Admin
{
    // Dormant internal orchestration: no scheduler, controller or worker start
    // calls this yet. Only synthetic private SQL tests invoke a wake.
    internal enum ImportWakeState { Idle, Progress, Completed, Stopped, Deferred, Uncertain }
    internal enum ImportWakeCheck { Unavailable, Ready, Live, Completed, Cancelled, Revoked, Deadline, Scope }
    internal enum ImportWakeObservation { Unavailable, Pending, Committed, Mixed, Stopped }
    internal sealed class ImportWakeCandidate
    {
        internal Guid Id{get;private set;}
        internal ImportLedgerAuthority Authority{get;private set;}
        internal ImportWakeCandidate(Guid id,ImportLedgerAuthority a){Id=id;Authority=a;}
    }
    internal sealed class ImportWakeMaintenance
    {
        internal Guid Id{get;private set;}
        internal bool Purge{get;private set;}
        internal ImportWakeMaintenance(Guid id,bool purge){Id=id;Purge=purge;}
    }
    internal sealed class ImportWakeReport
    {
        internal ImportWakeState State{get;private set;}
        internal ImportWakeObservation Observation{get;private set;}
        internal int BatchRows{get;private set;}
        internal bool MaintenanceChanged{get;private set;}
        internal ImportWakeReport(ImportWakeState state,int rows,bool maintenance,ImportWakeObservation observation=ImportWakeObservation.Unavailable)
        {State=state;BatchRows=rows;MaintenanceChanged=maintenance;Observation=observation;}
    }

    internal sealed partial class AdminStudentImportLedgerStore
    {
        // No row ciphertext, workbook, names, codes or raw session/stamp values.
        // At most the admitted global active cap; due order lets healthy jobs
        // proceed even if another record cannot reconcile.
        internal IReadOnlyList<ImportWakeCandidate> ReadWakeCandidates()
        {
            return Owned<IReadOnlyList<ImportWakeCandidate>>((c,t)=>{
                var list=new List<ImportWakeCandidate>();
                using(var cmd=Cmd(c,t,@"DECLARE @now datetime2=SYSUTCDATETIME();
SELECT TOP(@take) JobId,OwnerUserId,OwnerSchoolId,DestinationSchoolId,SchoolYear,SessionSha256,StampSha256
FROM dbo.AdminStudentImportJobs WHERE IsTerminal=0 AND
((State=0 AND (AvailableAtUtc<=@now OR CancelRequestedAtUtc IS NOT NULL OR DeadlineUtc<=@now))
 OR (State=1 AND LeaseUntilUtc<=@now))
ORDER BY COALESCE(AvailableAtUtc,LeaseUntilUtc),JobId;",P("@take",MaxActive)))
                using(var rd=cmd.ExecuteReader())while(rd.Read())
                    list.Add(new ImportWakeCandidate(rd.GetGuid(0),new ImportLedgerAuthority(rd.GetInt32(1),
                        rd.IsDBNull(2)?(int?)null:rd.GetInt32(2),rd.GetInt32(3),rd.IsDBNull(4)?null:rd.GetString(4),
                        (byte[])rd[5],(byte[])rd[6])));
                return list.AsReadOnly();
            },null);
        }
        internal ImportWakeCheck InspectWake(ImportWakeCandidate item,Guid? lease)
        {
            if(item==null||item.Id==Guid.Empty||item.Authority?.IsValid!=true||lease==Guid.Empty)return ImportWakeCheck.Unavailable;
            var a=item.Authority;
            return Owned((c,t)=>{
                bool owner=OwnerCurrent(c,t,a);
                var j=ReadJob(c,t,item.Id,a.OwnerId,null);
                if(!Matches(j,a)||!Reconciled(c,t,item.Id))return ImportWakeCheck.Unavailable;
                if(j.Terminal)return ImportWakeCheck.Completed;
                var now=(DateTime)Scalar(c,t,"SELECT SYSUTCDATETIME()");
                bool live=j.State==1&&j.LeaseUntil.HasValue&&j.LeaseUntil.Value>now;
                if(live?(!lease.HasValue||j.Lease!=lease):lease.HasValue)return ImportWakeCheck.Live;
                if(j.Cancel.HasValue)return ImportWakeCheck.Cancelled;
                if(!owner)return ImportWakeCheck.Revoked;
                if(j.Deadline<=now)return ImportWakeCheck.Deadline;
                if(!DestinationCurrent(c,t,a))return ImportWakeCheck.Scope;
                return ImportWakeCheck.Ready;
            },ImportWakeCheck.Unavailable);
        }
        // Only a successful, fully reconciled batch can voluntarily release a
        // nonterminal continuation. All state transitions are exact owner/job/
        // live lease CAS; an expired or superseded claimant cannot affect it.
        internal bool ReleaseWakeContinuation(PreparedImportBatch batch)
        {
            if(batch==null||batch.Authority?.IsValid!=true)return false;
            var a=batch.Authority;
            return Owned((c,t)=>{
                if(!OwnerCurrent(c,t,a))return false;
                var j=ReadJob(c,t,batch.JobId,a.OwnerId,null);
                if(!Matches(j,a)||!Reconciled(c,t,batch.JobId)||j.Terminal||j.State!=1||j.Lease!=batch.Lease||
                   j.Cancel.HasValue||!DestinationCurrent(c,t,a)||j.Processed>=j.Total||
                   ObserveLocked(c,t,batch)!=ImportWakeObservation.Committed)return false;
                return Run(c,t,@"DECLARE @now datetime2=SYSUTCDATETIME();
UPDATE dbo.AdminStudentImportJobs SET State=0,LeaseToken=NULL,LeaseUntilUtc=NULL,
AvailableAtUtc=CASE WHEN DATEADD(second,1,@now)<DeadlineUtc THEN DATEADD(second,1,@now) ELSE DeadlineUtc END
WHERE JobId=@id AND IsTerminal=0 AND State=1 AND LeaseToken=@lease AND LeaseUntilUtc>@now AND DeadlineUtc>@now
AND CancelRequestedAtUtc IS NULL AND ProcessedRows=@processed;",
                    P("@id",batch.JobId),P("@lease",batch.Lease),P("@processed",j.Processed))==1;
            },false);
        }
        // Read-only authoritative observation after an uncertain or denied
        // commit. Does not claim, release, retry, decrypt or manufacture a result.
        // Any committed outcome with an exact input digest is authoritative;
        // an original per-row retry may have chosen a known error receipt.
        internal ImportWakeObservation ObserveWakeBatch(PreparedImportBatch batch)
        {
            if(batch==null||batch.Authority?.IsValid!=true||batch.Items==null||batch.Items.Count<1||
                batch.Items.Count>AdminUserImportService.BatchSize)return ImportWakeObservation.Unavailable;
            var a=batch.Authority;
            return Owned((c,t)=>{
                if(!OwnerCurrent(c,t,a))return ImportWakeObservation.Unavailable;
                var j=ReadJob(c,t,batch.JobId,a.OwnerId,null);
                if(!Matches(j,a)||!Reconciled(c,t,batch.JobId)||!DestinationCurrent(c,t,a))return ImportWakeObservation.Unavailable;
                return ObserveLocked(c,t,batch);
            },ImportWakeObservation.Unavailable);
        }
        private static ImportWakeObservation ObserveLocked(SqlConnection c,SqlTransaction t,PreparedImportBatch batch)
        {
            if(batch.Items==null||batch.Items.Count<1||batch.Items.Count>AdminUserImportService.BatchSize)return ImportWakeObservation.Unavailable;
            var expected=batch.Items.ToDictionary(x=>x.Ordinal,x=>x.Pending.Digest);
            int pending=0,done=0,stopped=0;
            // One bounded metadata query, no per-row round trip or receipt bytes.
            using(var cmd=Cmd(c,t,@"SELECT r.RowOrdinal,r.InputCipherSha256,r.Outcome,
CASE WHEN r.Outcome=1 AND u.Id IS NULL THEN 0 ELSE 1 END,
CASE WHEN r.Outcome IN(1,2) AND r.ResultCipher IS NULL THEN 0 ELSE 1 END
FROM dbo.AdminStudentImportRows r LEFT JOIN dbo.Users u ON u.Id=r.CreatedUserId
WHERE r.JobId=@id AND r.RowOrdinal BETWEEN @first AND @last;",
                P("@id",batch.JobId),P("@first",expected.Keys.Min()),P("@last",expected.Keys.Max())))
            using(var rd=cmd.ExecuteReader())while(rd.Read())
            {
                int ordinal=rd.GetInt16(0);
                if(!expected.TryGetValue(ordinal,out var digest))continue;
                if(!AdminStudentImportEnvelopeProtector.SameDigest(digest,(byte[])rd[1])||rd.GetInt32(3)!=1||rd.GetInt32(4)!=1)
                    return ImportWakeObservation.Unavailable;
                expected.Remove(ordinal);
                switch(rd.GetByte(2))
                {
                    case 0:pending++;break;
                    case 1:case 2:done++;break;
                    case 3:stopped++;break;
                    default:return ImportWakeObservation.Unavailable;
                }
            }
            if(expected.Count!=0)return ImportWakeObservation.Unavailable;
            if(pending==batch.Items.Count)return ImportWakeObservation.Pending;
            if(done==batch.Items.Count)return ImportWakeObservation.Committed;
            if(stopped==batch.Items.Count)return ImportWakeObservation.Stopped;
            return ImportWakeObservation.Mixed;
        }
        // Reprove a stale class/subject on an exact authenticated prepared row
        // under the same owner/job transaction and live lease before stopping.
        // SQL/crypto uncertainty alone cannot invoke this state transition.
        internal bool StopWakeInvalidPreparedScope(PreparedImportBatch batch)
        {
            if(batch==null||batch.Authority?.IsValid!=true)return false;
            var a=batch.Authority;
            return Owned((c,t)=>{
                if(!OwnerCurrent(c,t,a))return false;
                var j=ReadJob(c,t,batch.JobId,a.OwnerId,null);
                if(!Matches(j,a)||!Reconciled(c,t,batch.JobId)||j.Terminal||j.State!=1||j.Lease!=batch.Lease||
                    j.Cancel.HasValue||!DestinationCurrent(c,t,a))return false;
                var now=(DateTime)Scalar(c,t,"SELECT SYSUTCDATETIME()");
                if(!j.LeaseUntil.HasValue||j.LeaseUntil.Value<=now||j.Deadline<=now)return false;
                foreach(var item in batch.Items.Where(x=>x.Created!=null))
                {
                    if((int)Scalar(c,t,@"SELECT COUNT(*) FROM dbo.AdminStudentImportRows WHERE JobId=@id
AND RowOrdinal=@ordinal AND Outcome=0 AND InputCipherSha256=@digest;",P("@id",batch.JobId),
                        P("@ordinal",item.Ordinal),Binary("@digest",item.Pending.Digest))==1&&
                        !PreparedScope(c,t,a,item.Created.Account))
                        return StopLocked(c,t,j,now,true,4,"scope-hold");
                }
                return false;
            },false);
        }
        // At most one retention candidate per wake. Rotation skips an
        // unreconciled/corrupt terminal record instead of starving other jobs.
        internal ImportWakeMaintenance ReadWakeMaintenance(Guid after)
        {
            return Owned<ImportWakeMaintenance>((c,t)=>{
                using(var cmd=Cmd(c,t,@"DECLARE @now datetime2=SYSUTCDATETIME();
SELECT TOP(1) JobId,CONVERT(bit,CASE WHEN PurgedAtUtc IS NULL THEN 1 ELSE 0 END)
FROM dbo.AdminStudentImportJobs WHERE IsTerminal=1 AND
((PurgedAtUtc IS NULL AND ReceiptExpiresAtUtc<=@now) OR
 (PurgedAtUtc IS NOT NULL AND MetadataExpiresAtUtc<=@now))
ORDER BY CASE WHEN JobId>@after THEN 0 ELSE 1 END,JobId;",P("@after",after)))
                using(var rd=cmd.ExecuteReader())return rd.Read()?new ImportWakeMaintenance(rd.GetGuid(0),rd.GetBoolean(1)):null;
            },null);
        }
    }

    internal sealed class AdminStudentImportWake
    {
        private readonly Func<ItExamDbContext> _open;
        private readonly Func<AdminStudentImportLedgerStore,PreparedImportBatch,ImportBatchResult> _commit;
        private Guid _maintenanceCursor;
        private int _running;
        // The optional commit seam is internal and used solely by the private
        // SQL fixture to model lost reply after the actual batch commit.
        internal AdminStudentImportWake(Func<ItExamDbContext> open,
            Func<AdminStudentImportLedgerStore,PreparedImportBatch,ImportBatchResult> commit=null)
        {
            _open=open??throw new ArgumentNullException(nameof(open));
            _commit=commit??((store,batch)=>store.CommitBatchWithKnownFallback(batch));
        }
        private T With<T>(Func<AdminStudentImportLedgerStore,T> action)
        {using(var db=_open())return action(new AdminStudentImportLedgerStore(db));}
        private bool Stop(ImportWakeCandidate item,Guid? lease,ImportWakeCheck check)
        {
            ImportStopReason reason;
            switch(check)
            {
                case ImportWakeCheck.Cancelled:reason=ImportStopReason.Cancelled;break;
                case ImportWakeCheck.Revoked:reason=ImportStopReason.OwnerRevoked;break;
                case ImportWakeCheck.Deadline:reason=ImportStopReason.Deadline;break;
                case ImportWakeCheck.Scope:reason=ImportStopReason.ScopeHold;break;
                default:return false;
            }
            return With(s=>s.StopPending(item.Id,lease,item.Authority,reason));
        }
        internal ImportWakeReport RunOnce(CancellationToken stopping)
        {
            if(stopping.IsCancellationRequested||Interlocked.Exchange(ref _running,1)!=0)return new ImportWakeReport(ImportWakeState.Deferred,0,false);
            bool maintenance=false;int rows=0;
            try
            {
                var clock=Stopwatch.StartNew();
                var keep=With(s=>s.ReadWakeMaintenance(_maintenanceCursor));
                if(keep!=null)
                {
                    _maintenanceCursor=keep.Id;
                    maintenance=With(s=>keep.Purge?s.PurgeExpiredReceipt(keep.Id):s.DeleteExpiredMetadata(keep.Id));
                }
                if(stopping.IsCancellationRequested)return new ImportWakeReport(ImportWakeState.Deferred,0,maintenance);
                var candidates=With(s=>s.ReadWakeCandidates());
                if(candidates==null)return new ImportWakeReport(ImportWakeState.Uncertain,0,maintenance);
                bool stopped=false,uncertain=false;
                foreach(var item in candidates)
                {
                    if(stopping.IsCancellationRequested||clock.Elapsed>TimeSpan.FromSeconds(45))
                        return new ImportWakeReport(ImportWakeState.Deferred,0,maintenance);
                    var check=With(s=>s.InspectWake(item,null));
                    if(check!=ImportWakeCheck.Ready)
                    {
                        // A cancelled/revoked/deadline/scope-invalid job can be
                        // stopped, but at most one active stop per wake. Never
                        // block another healthy candidate merely because the
                        // first row cannot be reconciled.
                        if(check==ImportWakeCheck.Unavailable)uncertain=true;
                        if(!stopped)stopped=Stop(item,null,check);
                        continue;
                    }
                    Guid? lease=With(s=>s.Claim(item.Id,item.Authority));
                    if(!lease.HasValue)continue;
                    if(stopping.IsCancellationRequested)return new ImportWakeReport(ImportWakeState.Deferred,0,maintenance);
                    var batch=With(s=>s.PreparePendingBatch(item.Id,lease.Value,item.Authority));
                    if(batch==null)
                    {
                        check=With(s=>s.InspectWake(item,lease.Value));
                        if(!stopped&&Stop(item,lease.Value,check))return new ImportWakeReport(ImportWakeState.Stopped,0,maintenance);
                        // Unreadable key/frame, SQL or stale scope are not proof
                        // of a valid terminal failure. Preserve protected input;
                        // only a later normal claim after natural expiry may retry.
                        return new ImportWakeReport(ImportWakeState.Uncertain,0,maintenance);
                    }
                    if(stopping.IsCancellationRequested)return new ImportWakeReport(ImportWakeState.Deferred,0,maintenance);
                    rows=batch.Items.Count;
                    ImportBatchResult committed;
                    try{committed=With(s=>_commit(s,batch));}
                    catch(Exception){committed=null;} // lost reply: observe only; never repeat this execution
                    if(committed==null||committed.Decision==ImportBatchDecision.Unknown||
                        committed.Decision==ImportBatchDecision.ConstraintRolledBack)
                    {
                        var observed=With(s=>s.ObserveWakeBatch(batch));
                        return new ImportWakeReport(ImportWakeState.Uncertain,rows,maintenance,observed);
                    }
                    check=With(s=>s.InspectWake(item,lease.Value));
                    if(committed.Decision==ImportBatchDecision.Denied)
                    {
                        if(!stopped&&(Stop(item,lease.Value,check)||With(s=>s.StopWakeInvalidPreparedScope(batch))))
                            return new ImportWakeReport(ImportWakeState.Stopped,rows,maintenance);
                        return new ImportWakeReport(ImportWakeState.Uncertain,rows,maintenance,With(s=>s.ObserveWakeBatch(batch)));
                    }
                    if(check==ImportWakeCheck.Completed)return new ImportWakeReport(ImportWakeState.Completed,rows,maintenance);
                    if(stopping.IsCancellationRequested)return new ImportWakeReport(ImportWakeState.Deferred,rows,maintenance);
                    if(!stopped&&Stop(item,lease.Value,check))return new ImportWakeReport(ImportWakeState.Stopped,rows,maintenance);
                    return new ImportWakeReport(With(s=>s.ReleaseWakeContinuation(batch))?ImportWakeState.Progress:ImportWakeState.Uncertain,
                        rows,maintenance);
                }
                return new ImportWakeReport(stopped?ImportWakeState.Stopped:uncertain?ImportWakeState.Uncertain:ImportWakeState.Idle,0,maintenance);
            }
            catch(Exception){return new ImportWakeReport(ImportWakeState.Uncertain,rows,maintenance);}
            finally {Volatile.Write(ref _running,0);}
        }
    }
}
