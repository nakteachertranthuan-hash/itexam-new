using System;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Migrations;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Questions;
using Newtonsoft.Json;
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

        [Test]
        [NonParallelizable]
        public async Task ExamUtcDisplayPrivateSqlRespectsHiddenReceiptAndArtifactScope()
        {
            var configured=Environment.GetEnvironmentVariable("ITEXAM_ATTEMPT_TEST_SQL");
            if(string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Set ITEXAM_ATTEMPT_TEST_SQL for private LocalDB.");
            var sql=new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource,Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity,Is.True);
            Assert.That(sql.InitialCatalog,Does.StartWith("ITExam_AttemptRace_"));
            Assert.That(sql.AttachDBFilename,Is.Empty);Assert.That(sql.FailoverPartner,Is.Empty);
            new DbMigrator(new Configuration {TargetDatabase=new DbConnectionInfo(sql.ConnectionString,"System.Data.SqlClient")}).Update();

            var utc=new DateTime(2026,12,25,20,15,30,DateTimeKind.Utc);
            var legacyLock=new DateTime(2026,12,26,3,14,0,DateTimeKind.Unspecified);
            var legacyCapture=legacyLock.AddSeconds(1);
            var student=new UserSessionModel {Role=UserRole.Student,Grade=GradeLevel.Grade6};
            int attemptId,artifactId,teacherId;
            using(var db=OpenDisplayContext(sql.ConnectionString))
            {
                var account=db.Users.Single(x=>x.Username=="hs_khoi6");
                teacherId=db.Users.Single(x=>x.Username=="gv_tinhoc").Id;
                student.UserId=account.Id;student.SchoolId=account.SchoolId;student.ClassId=account.ClassId;
                var question=new Question {Grade=GradeLevel.Grade6,SchoolId=student.SchoolId,CreatedByUserId=teacherId,
                    QuestionType=QuestionType.CloudPractice,ContentHtml="<p>Synthetic artifact</p>",
                    OptionsJson="{\"appType\":1}",AnswerKeyJson="{\"rubric\":\"fixture\"}"};
                var exam=new Exam {Title="Synthetic UTC display",Grade=GradeLevel.Grade6,SchoolId=student.SchoolId,
                    CreatedByUserId=teacherId,IsPublished=true,AllowStudentViewResult=false};
                exam.ExamQuestions.Add(new ExamQuestion {Question=question,Score=1m,OrderIndex=1});
                db.Exams.Add(exam);await db.SaveChangesAsync();
                var attempt=new ExamAttempt {ExamId=exam.Id,StudentId=student.UserId,ClassId=student.ClassId,
                    StartTime=legacyLock.AddMinutes(-30),ExpiresAt=legacyLock,SubmitTime=legacyLock,
                    Status=ExamAttemptStatus.Submitted,FocusMonitoringEnabled=true};
                db.ExamAttempts.Add(attempt);await db.SaveChangesAsync();attemptId=attempt.Id;
                var answer=ExamWorkflowService.NewPinnedAnswer(attemptId,
                    new ExamQuestion {QuestionId=question.Id,Question=question,Score=1m},legacyLock);
                answer.RequiresManualGrading=true;db.ExamAttemptAnswers.Add(answer);
                var artifact=new ExamPracticeArtifact {AttemptId=attemptId,QuestionId=question.Id,StudentId=student.UserId,
                    SchoolId=student.SchoolId.Value,AppType=WorkspaceAppType.GoogleDocs,CloudFileId="synthetic-only",
                    PermissionId="u:fixture",DriveLockedAt=legacyLock,CapturedAt=legacyCapture,DriveVerifiedAtUtc=utc};
                db.ExamPracticeArtifacts.Add(artifact);
                db.ExamFocusEvents.Add(new ExamFocusEvent {ExamAttemptId=attemptId,ClientEventId="synthetic-focus",
                    EventType=ExamFocusEvent.TabHidden,OccurredAtUtc=utc,DurationSeconds=12});
                await db.SaveChangesAsync();artifactId=artifact.Id;
            }
            using(var db=OpenDisplayContext(sql.ConnectionString))
            {
                var service=new ExamWorkflowService(db,new NoLoginForDisplay(),new QuestionStrategyFactory());
                var withheld=await service.GetAttemptResultAsync(attemptId,student);
                Assert.That(withheld.IsSuccess,Is.True,withheld.Message);
                Assert.That(withheld.Data.ResultWithheld,Is.True);
                Assert.That(withheld.Data.QuestionReviews,Is.Empty);
                Assert.That(withheld.Data.FocusEvents,Is.Empty);
                var staff=await service.GetAttemptResultAsync(attemptId,new UserSessionModel {Role=UserRole.Admin});
                Assert.That(staff.IsSuccess,Is.True,staff.Message);
                var display=staff.Data.QuestionReviews.Single().Artifact;
                var focus=staff.Data.FocusEvents.Single();
                Assert.That(display.DriveVerifiedAtUtc.Value.Kind,Is.EqualTo(DateTimeKind.Unspecified));
                Assert.That(focus.OccurredAtUtc.Kind,Is.EqualTo(DateTimeKind.Unspecified));
                Assert.That(display.DriveVerifiedAtVietnamText,Is.EqualTo("03:15:30 26/12/2026"));
                Assert.That(display.HasVerifiedOriginal,Is.True);
                Assert.That(display.OriginalViewUrl,Is.Null,"Verification display never publishes an unverified reader link.");
                Assert.That(focus.OccurredAtVietnamText,Is.EqualTo("26/12/2026 03:15:30"));
                Assert.That(focus.OccurredAtUtcText,Is.EqualTo("25/12/2026 20:15:30"));
                Assert.That(focus.DurationSeconds,Is.EqualTo(12));
                Assert.That(display.DriveLockedAt.Value.Ticks,Is.EqualTo(legacyLock.Ticks));
                Assert.That(display.CapturedAt.Value.Ticks,Is.EqualTo(legacyCapture.Ticks));

                // Existing login controller emits a UTC Z string from its UTC writer contract.
                // No authentication action is executed or changed here; characterize formatter only.
                File.WriteAllText("arch03-exam-display.json",JsonConvert.SerializeObject(new {
                    drive=display.DriveVerifiedAtVietnamText,focusVietnam=focus.OccurredAtVietnamText,
                    focusUtc=focus.OccurredAtUtcText,loginIso=utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture)
                }));
                var stored=db.ExamPracticeArtifacts.Single(a=>a.Id==artifactId);
                Assert.That(stored.DriveVerifiedAtUtc.Value.Ticks,Is.EqualTo(utc.Ticks));
                Assert.That(stored.DriveLockedAt.Value.Ticks,Is.EqualTo(legacyLock.Ticks));
                Assert.That(stored.CapturedAt.Value.Ticks,Is.EqualTo(legacyCapture.Ticks));
                Assert.That(db.ExamFocusEvents.AsNoTracking().Single(x=>x.ExamAttemptId==attemptId).OccurredAtUtc.Ticks,Is.EqualTo(utc.Ticks));
                // Synthetic mismatch only: placeholder must never disclose file/verification metadata.
                stored.StudentId=teacherId;await db.SaveChangesAsync();
            }
            using(var db=OpenDisplayContext(sql.ConnectionString))
            {
                var service=new ExamWorkflowService(db,new NoLoginForDisplay(),new QuestionStrategyFactory());
                var staff=await service.GetAttemptResultAsync(attemptId,new UserSessionModel {Role=UserRole.Admin});
                var blocked=staff.Data.QuestionReviews.Single().Artifact;
                Assert.That(blocked.ScopeMismatch,Is.True);
                Assert.That(blocked.DriveVerifiedAtVietnamText,Is.Null);
                Assert.That(blocked.DriveVerifiedAtUtc,Is.Null);
                Assert.That(blocked.OriginalViewUrl,Is.Null);
                TestContext.WriteLine("ARCH03 private SQL authorized Drive/focus stored UTC Vietnam display, hidden receipt and mismatch no metadata, unchanged legacy raw deadline/evidence.");
            }
        }

        private static ItExamDbContext OpenDisplayContext(string cs)
        {
            var db=new ItExamDbContext(); db.Database.Connection.ConnectionString=cs; return db;
        }
        private sealed class NoLoginForDisplay : IAuthVerificationService
        {
            public Task<model_Result<UserSessionModel>> VerifyActiveSessionAsync(bool forceDbCheck=true, bool requireCompletedProfile=true) =>
                throw new InvalidOperationException("No auth or external service call during display fixture.");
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
