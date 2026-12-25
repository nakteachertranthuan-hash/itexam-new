using System;
using itexam_v2.Common.Enums;
using itexam_v2.Models.Entities;

namespace itexam_v2.Services.Exams
{
    /// <summary>Shared examination timing policy; inputs must be expressed in the same time basis.</summary>
    internal static class ExamExpiryPolicy
    {
        internal const int NetworkGracePeriodSeconds = 30;

        internal static bool CanSweepExpired(ExamAttempt attempt, DateTime now) =>
            attempt.Status == ExamAttemptStatus.Doing && !AcceptsAnswers(attempt, now);

        internal static DateTime ExpirySweepCutoff(DateTime now) => now.AddSeconds(-NetworkGracePeriodSeconds);

        internal static bool AcceptsAnswers(ExamAttempt attempt, DateTime now) =>
            attempt.Status == ExamAttemptStatus.Doing &&
            now <= attempt.ExpiresAt.AddSeconds(NetworkGracePeriodSeconds);

        internal static bool HasExpired(ExamAttempt attempt, DateTime now) => now >= attempt.ExpiresAt;

        internal static int RemainingSeconds(DateTime expiresAt, DateTime now) =>
            (int)Math.Max(0, Math.Ceiling((expiresAt - now).TotalSeconds));
    }
}
