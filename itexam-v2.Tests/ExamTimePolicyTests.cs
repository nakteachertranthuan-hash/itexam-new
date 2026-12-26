using System;
using itexam_v2.Common.Enums;
using itexam_v2.Helpers;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Exams;
using NUnit.Framework;

namespace ItExam.Tests
{
    [TestFixture]
    public sealed class ExamTimePolicyTests
    {
        private sealed class FixedClock : IClock
        {
            public DateTime UtcNow { get; set; }
        }

        [Test]
        public void LegacyClockKeepsExistingServerLocalTimeBasis()
        {
            var utc = new DateTime(2026, 12, 25, 2, 0, 0, DateTimeKind.Utc);
            IClock clock = new FixedClock { UtcNow = utc };
            Assert.That(clock.LegacyLocalNow(), Is.EqualTo(utc.ToLocalTime()));
        }

        [Test]
        public void ExpiryGraceBoundaryRemainsInclusive()
        {
            var expires = new DateTime(2026, 12, 25, 9, 0, 0);
            var attempt = new ExamAttempt { Status = ExamAttemptStatus.Doing, ExpiresAt = expires };
            Assert.That(ExamExpiryPolicy.HasExpired(attempt, expires), Is.True);
            Assert.That(ExamExpiryPolicy.AcceptsAnswers(attempt, expires.AddSeconds(30)), Is.True);
            Assert.That(ExamExpiryPolicy.CanSweepExpired(attempt, expires.AddSeconds(30)), Is.False);
            Assert.That(ExamExpiryPolicy.CanSweepExpired(attempt, expires.AddSeconds(31)), Is.True);
            Assert.That(ExamExpiryPolicy.RemainingSeconds(expires, expires.AddSeconds(1)), Is.Zero);
        }
    }
}
