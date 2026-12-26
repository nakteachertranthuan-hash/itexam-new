using System;
using System.Threading;
using System.Threading.Tasks;

namespace itexam_v2.Services.Auth
{
    internal enum PasswordWorkAdmission
    {
        NotStarted,
        Acquired,
        QueueFull,
        TimedOut,
        Cancelled,
        ReservationExpired
    }

    /// <summary>
    /// Process-local CPU resource admission only, never an authentication or rate-limit
    /// decision. A caller must have reserved its distributed SQL quota first. No database
    /// work may occur while holding a lease. The finite queue prevents unbounded waiting
    /// tasks; callers explicitly refund unused reservation generations before any proof.
    /// </summary>
    internal sealed class LocalLoginPasswordWorkGate
    {
        internal const int MaximumOutstanding = 300;
        internal static readonly TimeSpan MaximumWait = TimeSpan.FromSeconds(60);
        // On the measured four-core hosted runner, keep at most two CPU-bound
        // proofs active, leaving capacity for SQL/HTTP. Smaller clients get one.
        internal static readonly LocalLoginPasswordWorkGate Shared =
            new LocalLoginPasswordWorkGate(Math.Max(1, Math.Min(2, Environment.ProcessorCount-1)),
                MaximumOutstanding, MaximumWait);

        private readonly SemaphoreSlim _slots;
        private readonly int _maximumOutstanding;
        private readonly TimeSpan _maximumWait;
        private int _outstanding;
        internal int ActiveLimit { get; }
        internal int Outstanding => Volatile.Read(ref _outstanding);

        internal LocalLoginPasswordWorkGate(int active, int maximumOutstanding, TimeSpan maximumWait)
        {
            if (active < 1 || active > 2 || maximumOutstanding < active ||
                maximumOutstanding > MaximumOutstanding || maximumWait <= TimeSpan.Zero || maximumWait > MaximumWait)
                throw new ArgumentOutOfRangeException(nameof(active));
            ActiveLimit = active;
            _maximumOutstanding = maximumOutstanding;
            _maximumWait = maximumWait;
            _slots = new SemaphoreSlim(active, active);
        }

        internal async Task<Lease> TryEnterAsync(CancellationToken cancellation, TimeSpan? remainingReservation = null)
        {
            if (cancellation.IsCancellationRequested)
                return new Lease(PasswordWorkAdmission.Cancelled, null);
            bool reservationBound = remainingReservation.HasValue && remainingReservation.Value <= _maximumWait;
            TimeSpan wait = reservationBound ? remainingReservation.Value : _maximumWait;
            if (wait <= TimeSpan.Zero)
                return new Lease(PasswordWorkAdmission.ReservationExpired, null);
            if (Interlocked.Increment(ref _outstanding) > _maximumOutstanding)
            {
                Interlocked.Decrement(ref _outstanding);
                return new Lease(PasswordWorkAdmission.QueueFull, null);
            }

            bool acquired = false, handedOff = false;
            try
            {
                try { acquired = await _slots.WaitAsync(wait, cancellation).ConfigureAwait(false); }
                catch (OperationCanceledException) { return new Lease(PasswordWorkAdmission.Cancelled, null); }
                if (!acquired) return new Lease(reservationBound ? PasswordWorkAdmission.ReservationExpired : PasswordWorkAdmission.TimedOut, null);
                var lease = new Lease(PasswordWorkAdmission.Acquired, this);
                handedOff = true;
                return lease;
            }
            finally
            {
                // Ownership transfers only after successful lease construction.
                if (!handedOff)
                {
                    if (acquired) _slots.Release();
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
            private LocalLoginPasswordWorkGate _owner;
            internal PasswordWorkAdmission Outcome { get; }
            internal bool Acquired => Outcome == PasswordWorkAdmission.Acquired;
            internal Lease(PasswordWorkAdmission outcome, LocalLoginPasswordWorkGate owner)
            { Outcome = outcome; _owner = owner; }

            // Idempotent dispose even if client/caller cancellation races cleanup.
            public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
        }
    }
}
