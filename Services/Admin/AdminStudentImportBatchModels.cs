using System;
using System.Collections.Generic;
using System.Linq;

namespace itexam_v2.Services.Admin
{
    internal enum ImportBatchDecision { Denied, Accepted, Existing, ConstraintRolledBack, Unknown }
    internal enum ImportBatchConstraint { None, Unique, ForeignKey }
    internal sealed class ImportBatchResult
    {
        internal ImportBatchDecision Decision {get;private set;}
        internal ImportBatchConstraint Constraint {get;private set;}
        internal ImportBatchResult(ImportBatchDecision decision,ImportBatchConstraint constraint=ImportBatchConstraint.None)
        {Decision=decision;Constraint=constraint;}
    }

    internal sealed class ImportBatchItem
    {
        internal PendingImportRow Pending{get;private set;}
        internal PreparedImportRow Created{get;private set;}
        internal PreparedImportErrorRow Error{get;private set;}
        internal int Ordinal=>Pending.Ordinal;
        internal byte[] ReceiptCipher=>Created!=null?Created.ReceiptCipher:Error.ReceiptCipher;
        private ImportBatchItem(){}
        internal static bool TryCreate(PendingImportRow pending,out ImportBatchItem item)
        {
            item=null;
            if(PreparedImportRow.TryCreate(pending,out var created))
            {item=new ImportBatchItem{Pending=pending,Created=created};return true;}
            if(PreparedImportErrorRow.TryCreate(pending,out var error))
            {item=new ImportBatchItem{Pending=pending,Error=error};return true;}
            return false;
        }
        internal ImportBatchItem RotateGeneratedEmail()
        {
            if(Created==null)return this;
            return new ImportBatchItem{Pending=Pending,Created=Created.RegenerateEmail()};
        }
        internal bool TryKnownError(AdminStudentImportLedgerStore.KnownFailureProof proof,out ImportBatchItem item)
        {
            item=null;
            if(Created==null||!PreparedImportErrorRow.TryCreateKnownFailure(Pending,proof,out var error))return false;
            item=new ImportBatchItem{Pending=Pending,Error=error};return true;
        }
    }

    internal sealed class PreparedImportBatch
    {
        internal Guid JobId{get;private set;}
        internal Guid Lease{get;private set;}
        internal ImportLedgerAuthority Authority{get;private set;}
        internal IReadOnlyList<ImportBatchItem> Items{get;private set;}
        private PreparedImportBatch(){}
        internal static bool SameAuthority(ImportLedgerAuthority a,ImportLedgerAuthority b)=>a?.IsValid==true&&b?.IsValid==true&&
            a.OwnerId==b.OwnerId&&a.OwnerSchoolId==b.OwnerSchoolId&&a.DestinationSchoolId==b.DestinationSchoolId&&
            string.Equals(a.SchoolYear,b.SchoolYear,StringComparison.Ordinal)&&
            AdminStudentImportEnvelopeProtector.SameDigest(a.SessionDigest,b.SessionDigest)&&
            AdminStudentImportEnvelopeProtector.SameDigest(a.StampDigest,b.StampDigest);
        private static bool ValidItems(IReadOnlyList<ImportBatchItem> items)
        {
            if(items==null||items.Count<1||items.Count>AdminUserImportService.BatchSize||items[0]?.Pending==null)return false;
            var head=items[0].Pending;
            if(head.JobId==Guid.Empty||head.Lease==Guid.Empty||head.Authority?.IsValid!=true)return false;
            int last=0;
            foreach(var item in items)
            {
                var p=item?.Pending;
                if(p==null||p.JobId!=head.JobId||p.Lease!=head.Lease||!SameAuthority(p.Authority,head.Authority)||
                    p.Ordinal<=last||p.Ordinal>1000||(item.Created==null)==(item.Error==null))return false;
                last=p.Ordinal;
            }
            return true;
        }
        private static PreparedImportBatch FromItems(IReadOnlyList<ImportBatchItem> items)
        {
            if(!ValidItems(items))return null;
            var copy=items.ToArray();var head=copy[0].Pending;
            return new PreparedImportBatch{JobId=head.JobId,Lease=head.Lease,Authority=head.Authority,Items=Array.AsReadOnly(copy)};
        }
        internal static bool TryCreate(IReadOnlyList<PendingImportRow> pending,out PreparedImportBatch batch)
        {
            batch=null;if(pending==null||pending.Count<1||pending.Count>AdminUserImportService.BatchSize)return false;
            try
            {
                var list=new List<ImportBatchItem>();
                foreach(var row in pending){if(!ImportBatchItem.TryCreate(row,out var item))return false;list.Add(item);}
                batch=FromItems(list);return batch!=null;
            }
            catch(Exception){return false;}
        }
        internal PreparedImportBatch ReplaceItems(IReadOnlyList<ImportBatchItem> items)
        {
            if(!ValidItems(items)||items.Count!=Items.Count)return null;
            for(int i=0;i<items.Count;i++)
                if(items[i].Pending!=Items[i].Pending)return null; // no substituted pending envelope
            return FromItems(items);
        }
        internal PreparedImportBatch Single(ImportBatchItem item)
        {
            if(item==null||!Items.Any(x=>x.Pending==item.Pending))return null;
            return FromItems(new[]{item});
        }
    }
}
