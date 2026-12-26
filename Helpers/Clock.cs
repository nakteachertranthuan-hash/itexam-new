using System;

namespace itexam_v2.Helpers
{
    /// <summary>UTC is the source of time. Legacy local timestamps must be migrated before their use can be removed.</summary>
    public interface IClock
    {
        DateTime UtcNow { get; }
    }

    public sealed class SystemClock : IClock
    {
        public static readonly IClock Instance = new SystemClock();
        public DateTime UtcNow => DateTime.UtcNow;
    }

    internal static class ClockExtensions
    {
        // Existing SQL datetime values in the exam workflow are server-local, not UTC.
        // Keep comparisons in the same time basis until the hosting time zone and existing
        // timestamps have been verified and converted in a maintenance window.
        internal static DateTime LegacyLocalNow(this IClock clock) => clock.UtcNow.ToLocalTime();
    }
}
