using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace itexam_v2.Services.Auth
{
    internal enum LoginAdmissionOutcome { NotStarted, Acquired, QueueFull, TimedOut, Cancelled }

    /// <summary>
    /// Bounded process-local login ingress resource control, not rate limiting or
    /// authorization. Queue before credential SQL and durable quota reservation.
    /// The inner CPU gate still owns KDF-only work. An acquired outer permit lives
    /// through SQL, proof, account transaction and exact reservation reconciliation.
    /// </summary>
    internal sealed class LocalLoginAdmissionGate
    {
        internal const int MaximumOutstanding=300;
        internal static readonly TimeSpan MaximumWait=TimeSpan.FromSeconds(60);
        internal static readonly LocalLoginAdmissionGate Shared=new LocalLoginAdmissionGate(
            Math.Max(2,Math.Min(4,Environment.ProcessorCount)),MaximumOutstanding,MaximumWait);
        private readonly SemaphoreSlim _slots;
        private readonly int _maximumOutstanding;
        private readonly TimeSpan _maximumWait;
        private int _outstanding;
        internal int ActiveLimit { get; }
        internal TimeSpan WaitLimit => _maximumWait;
        internal int Outstanding => Volatile.Read(ref _outstanding);

        internal LocalLoginAdmissionGate(int active,int maximumOutstanding,TimeSpan maximumWait)
        {
            if(active<1 || active>8 || maximumOutstanding<active ||
                maximumOutstanding>MaximumOutstanding || maximumWait<=TimeSpan.Zero || maximumWait>MaximumWait)
                throw new ArgumentOutOfRangeException(nameof(active));
            ActiveLimit=active;
            _maximumOutstanding=maximumOutstanding;
            _maximumWait=maximumWait;
            _slots=new SemaphoreSlim(active,active);
        }

        internal async Task<Lease> TryEnterAsync(CancellationToken cancellation)
        {
            if(cancellation.IsCancellationRequested) return new Lease(LoginAdmissionOutcome.Cancelled,null);
            if(Interlocked.Increment(ref _outstanding)>_maximumOutstanding)
            {
                Interlocked.Decrement(ref _outstanding);
                return new Lease(LoginAdmissionOutcome.QueueFull,null);
            }
            bool acquired=false,handedOff=false;
            var timer=Stopwatch.StartNew();
            try
            {
                try { acquired=await _slots.WaitAsync(_maximumWait,cancellation).ConfigureAwait(false); }
                catch(OperationCanceledException) { return new Lease(LoginAdmissionOutcome.Cancelled,null); }
                // If the waiter acquired near timeout but its continuation was delayed,
                // still enforce the monotonic pre-SQL deadline and disconnect check.
                if(cancellation.IsCancellationRequested) return new Lease(LoginAdmissionOutcome.Cancelled,null);
                if(!acquired || timer.Elapsed>=_maximumWait) return new Lease(LoginAdmissionOutcome.TimedOut,null);
                var lease=new Lease(LoginAdmissionOutcome.Acquired,this);
                handedOff=true;
                return lease;
            }
            finally
            {
                if(!handedOff)
                {
                    if(acquired) _slots.Release();
                    Interlocked.Decrement(ref _outstanding);
                }
            }
        }

        private void Release()
        {
            _slots.Release();
            Interlocked.Decrement(ref _outstanding);
        }

        internal sealed class Lease : IDisposable
        {
            private LocalLoginAdmissionGate _owner;
            internal LoginAdmissionOutcome Outcome { get; }
            internal bool Acquired => Outcome==LoginAdmissionOutcome.Acquired;
            internal Lease(LoginAdmissionOutcome outcome,LocalLoginAdmissionGate owner)
            { Outcome=outcome;_owner=owner; }
            public void Dispose()=>Interlocked.Exchange(ref _owner,null)?.Release();
        }
    }
}
