using System;
using itexam_v2.Common.Enums;
using itexam_v2.Helpers;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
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

        [TestCase(-1001, false, true, false, 2)]
        [TestCase(-1, false, true, false, 1)]
        [TestCase(0, true, true, false, 0)]
        [TestCase(1, true, true, false, 0)]
        [TestCase(29999, true, true, false, 0)]
        [TestCase(30000, true, true, false, 0)]
        [TestCase(30001, true, false, true, 0)]
        public void LegacyGraceDisplayAndSweepShareInclusiveBoundary(int offsetMilliseconds,
            bool expired, bool accepts, bool sweep, int remaining)
        {
            // The legacy timestamps deliberately remain in their existing local/unspecified basis.
            var expires = new DateTime(2026, 12, 25, 9, 0, 0, DateTimeKind.Unspecified);
            var now = expires.AddMilliseconds(offsetMilliseconds);
            var attempt = new ExamAttempt { Status = ExamAttemptStatus.Doing, ExpiresAt = expires };
            Assert.That(ExamExpiryPolicy.NetworkGracePeriodSeconds, Is.EqualTo(30));
            Assert.That(ExamExpiryPolicy.HasExpired(attempt, now), Is.EqualTo(expired));
            Assert.That(ExamExpiryPolicy.AcceptsAnswers(attempt, now), Is.EqualTo(accepts));
            Assert.That(ExamExpiryPolicy.CanSweepExpired(attempt, now), Is.EqualTo(sweep));
            Assert.That(ExamExpiryPolicy.RemainingSeconds(expires, now), Is.EqualTo(remaining));
            Assert.That(expires >= ExamExpiryPolicy.ExpirySweepCutoff(now), Is.EqualTo(accepts),
                "Shared comparison at the in-memory boundary; SQL column/parameter precision is a separate integration contract.");
        }

        [TestCase(ExamAttemptStatus.Submitted)]
        [TestCase(ExamAttemptStatus.TimeoutSubmitted)]
        public void FinalizedAttemptsCannotAcceptOrBeSweptEvenWithinGrace(ExamAttemptStatus status)
        {
            var expires = new DateTime(2026, 12, 25, 9, 0, 0);
            var attempt = new ExamAttempt { Status = status, ExpiresAt = expires };
            foreach (var now in new[] { expires.AddSeconds(-1), expires, expires.AddSeconds(30), expires.AddSeconds(31) })
            {
                Assert.That(ExamExpiryPolicy.AcceptsAnswers(attempt, now), Is.False);
                Assert.That(ExamExpiryPolicy.CanSweepExpired(attempt, now), Is.False);
            }
        }

        [Test]
        public void LegacyGraceStopsAtFirstTickAfterInclusiveBoundary()
        {
            var expires = new DateTime(2026, 12, 25, 9, 0, 0);
            var attempt = new ExamAttempt { Status = ExamAttemptStatus.Doing, ExpiresAt = expires };
            Assert.That(ExamExpiryPolicy.AcceptsAnswers(attempt, expires.AddSeconds(30)), Is.True);
            Assert.That(ExamExpiryPolicy.AcceptsAnswers(attempt, expires.AddSeconds(30).AddTicks(1)), Is.False);
            Assert.That(ExamExpiryPolicy.CanSweepExpired(attempt, expires.AddSeconds(30).AddTicks(1)), Is.True);
        }

        [Test]
        public void VerifiedUtcInstantKeepsUtcAndDisplaysVietnamWithoutUsingHostLocalZone()
        {
            var utc = new DateTime(2026, 12, 25, 20, 15, 0, DateTimeKind.Utc);
            var clock = new FixedClock { UtcNow = utc };
            Assert.That(SystemClock.Instance.UtcNow.Kind, Is.EqualTo(DateTimeKind.Utc));
            Assert.That(VerifiedUtcInstant.FromClock(clock), Is.EqualTo(utc));
            var local = VerifiedUtcInstant.ToVietnamDisplay(utc);
            Assert.That(local.Offset, Is.EqualTo(TimeSpan.FromHours(7)));
            Assert.That(local.DateTime, Is.EqualTo(new DateTime(2026, 12, 26, 3, 15, 0)));
            Assert.That(local.UtcDateTime, Is.EqualTo(utc));
            Assert.That(utc.Kind, Is.EqualTo(DateTimeKind.Utc));
        }

        [TestCase(DateTimeKind.Utc)]
        [TestCase(DateTimeKind.Unspecified)]
        public void DriveVerificationVietnamDisplayUsesKnownUtcNotHostTime(DateTimeKind kind)
        {
            var verified = new DateTime(2026,12,25,20,15,30,kind);
            var legacyLock = new DateTime(2026,12,26,3,14,0,DateTimeKind.Unspecified);
            var legacyCapture = legacyLock.AddSeconds(1);
            var summary = new ExamPracticeArtifactSummary { AppType=WorkspaceAppType.GoogleDocs,
                HasDriveFile=true, HasPrivateDriveFile=true, DriveLockedAt=legacyLock,
                CapturedAt=legacyCapture, DriveVerifiedAtUtc=verified };
            Assert.That(summary.HasVerifiedOriginal,Is.True);
            Assert.That(summary.OriginalViewUrl,Is.Null,"Display does not grant direct Drive access.");
            Assert.That(summary.DriveVerifiedAtVietnamText,Is.EqualTo("03:15:30 26/12/2026"));
            Assert.That(summary.DriveVerifiedAtUtc.Value.Kind,Is.EqualTo(kind));
            Assert.That(summary.DriveLockedAt.Value.Ticks,Is.EqualTo(legacyLock.Ticks));
            Assert.That(summary.CapturedAt.Value.Ticks,Is.EqualTo(legacyCapture.Ticks));
            summary.ScopeMismatch=true;
            Assert.That(summary.DriveVerifiedAtVietnamText,Is.Null);
            summary.ScopeMismatch=false;
            summary.DriveVerifiedAtUtc=DateTime.SpecifyKind(verified,DateTimeKind.Local);
            Assert.That(summary.DriveVerifiedAtVietnamText,Is.Null,"Unexpected typed local value must not be relabeled.");
            summary.DriveVerifiedAtUtc=null;
            Assert.That(summary.DriveVerifiedAtVietnamText,Is.Null);
        }

        [TestCase(DateTimeKind.Utc)]
        [TestCase(DateTimeKind.Unspecified)]
        public void FocusEventDisplaysStoredUtcAlongsideVietnamWithoutChangingEvidence(DateTimeKind kind)
        {
            var instant=new DateTime(2026,12,25,20,15,30,kind);
            var focus=new ExamFocusEventViewModel { EventType=ExamFocusEvent.TabHidden,
                OccurredAtUtc=instant, DurationSeconds=12, Note="Synthetic signal" };
            Assert.That(focus.OccurredAtVietnamText,Is.EqualTo("26/12/2026 03:15:30"));
            Assert.That(focus.OccurredAtUtcText,Is.EqualTo("25/12/2026 20:15:30"));
            Assert.That(focus.OccurredAtUtc.Ticks,Is.EqualTo(instant.Ticks));
            Assert.That(focus.OccurredAtUtc.Kind,Is.EqualTo(kind));
            Assert.That(focus.DurationSeconds,Is.EqualTo(12));
            focus.OccurredAtUtc=DateTime.SpecifyKind(instant,DateTimeKind.Local);
            Assert.That(focus.OccurredAtVietnamText,Is.Null);
            Assert.That(focus.OccurredAtUtcText,Is.Null);
        }

        [TestCase(DateTimeKind.Unspecified)]
        [TestCase(DateTimeKind.Local)]
        public void VerifiedUtcInstantRejectsHistoricalOrLocalValues(DateTimeKind kind)
        {
            var unknown = new DateTime(2026, 12, 25, 9, 0, 0, kind);
            Assert.Throws<ArgumentException>(() => VerifiedUtcInstant.FromClock(new FixedClock { UtcNow = unknown }));
            Assert.Throws<ArgumentException>(() => VerifiedUtcInstant.ToVietnamDisplay(unknown));
        }
    }
}
