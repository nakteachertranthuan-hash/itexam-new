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

    /// <summary>
    /// Contract for future fields with explicit UTC-instant provenance only. Never call this
    /// to reinterpret legacy SQL datetime/calendar values. No existing writer is switched.
    /// </summary>
    internal static class VerifiedUtcInstant
    {
        internal static DateTime FromClock(IClock clock)
        {
            if (clock == null) throw new ArgumentNullException(nameof(clock));
            return RequireUtc(clock.UtcNow);
        }

        internal static DateTimeOffset ToVietnamDisplay(DateTime utc)
        {
            // Windows/.NET Framework time zone ID corresponding to Vietnam's business zone.
            // Converting an explicitly known UTC instant avoids using the IIS server's zone.
            return TimeZoneInfo.ConvertTime(new DateTimeOffset(RequireUtc(utc)),
                TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time"));
        }

        private static DateTime RequireUtc(DateTime value)
        {
            if (value.Kind != DateTimeKind.Utc)
                throw new ArgumentException("A verified UTC instant is required; do not reinterpret local or unknown history.", nameof(value));
            return value;
        }
    }

    internal static class ClockExtensions
    {
        // Existing exam comparisons use the application's server-local time basis, but this
        // does not establish the provenance of stored historical values. Keep that behavior
        // until a separately reviewed, provenance-aware UTC migration.
        internal static DateTime LegacyLocalNow(this IClock clock) => clock.UtcNow.ToLocalTime();
    }
}
