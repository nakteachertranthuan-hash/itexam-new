using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Security;
using System.Web.SessionState;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Teacher;
using itexam_v2.Services.Auth;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class LoginDeviceGuardTests
    {
        private static readonly DateTime Now = new DateTime(2026, 11, 26, 8, 0, 0, DateTimeKind.Utc);
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(20);

        [TestCase(UserRole.Teacher, 60)]
        [TestCase(UserRole.Student, 30)]
        [TestCase(UserRole.Admin, 20)]
        [TestCase(UserRole.Principal, 20)]
        public void RoleIdleCutoffBlocksASecondLoginUntilTheOwnerExpires(UserRole role, int minutes)
        {
            var user = ActiveStudent();
            user.Role = role;
            LoginDeviceGuardService.StartSession(user, Now);
            var owner = SessionFor(user);
            var before = Now.AddMinutes(minutes - 1);
            var cutoff = Now.AddMinutes(minutes);

            Assert.That(SessionIdlePolicy.ForRole(role), Is.EqualTo(TimeSpan.FromMinutes(minutes)));
            Assert.That(LoginDeviceGuardService.HasValidSession(user, before), Is.True);
            Assert.That(LoginDeviceGuardService.TryStartUnclaimedSession(user, before), Is.False);
            Assert.That(user.SecurityStamp, Is.EqualTo(owner.SecurityStamp));
            Assert.That(LoginDeviceGuardService.HasValidSession(user, cutoff), Is.False);
            Assert.That(LoginDeviceGuardService.TryStartUnclaimedSession(user, cutoff), Is.True);
            Assert.That(user.SecurityStamp, Is.Not.EqualTo(owner.SecurityStamp));
        }

        [TestCase(UserRole.Teacher, 60)]
        [TestCase(UserRole.Student, 30)]
        [TestCase(UserRole.Admin, 20)]
        public void SessionAndNonpersistentAuthTicketUseTheAccountIdleWindow(UserRole role, int minutes)
        {
            var prior = HttpContext.Current;
            using (var output = new StringWriter())
            {
                var context = new HttpContext(new HttpRequest("", "http://localhost/Account/Login", ""), new HttpResponse(output));
                var state = new HttpSessionStateContainer("session", new SessionStateItemCollection(),
                    new HttpStaticObjectsCollection(), 60, true, HttpCookieMode.UseCookies, SessionStateMode.Custom, false);
                SessionStateUtility.AddHttpSessionStateToContext(context, state);
                HttpContext.Current = context;
                try
                {
                    new SessionHelper().SetSession(new UserSessionModel { Role = role });
                    Assert.That(context.Session.Timeout, Is.EqualTo(minutes));

                    var now = Now.ToLocalTime();
                    var lifetime = SessionIdlePolicy.ForRole(role);
                    var ticket = SessionHelper.CreateAuthTicket("owner", now, lifetime, "/");
                    Assert.That(ticket.IsPersistent, Is.False);
                    Assert.That(ticket.Expiration, Is.EqualTo(now.AddMinutes(minutes)));
                    Assert.That(SessionHelper.NeedsAuthCookieRenewal(ticket, "owner", now, lifetime), Is.False);
                    Assert.That(SessionHelper.NeedsAuthCookieRenewal(ticket, "owner", now.AddMinutes(1), lifetime), Is.True);
                }
                finally
                {
                    HttpContext.Current = prior;
                }
            }
        }

        [Test]
        public void SqlSessionPayloadsSurviveSessionStateSerialization()
        {
            var user = SessionFor(ActiveStudent());
            user.VerifiedGoogleSubject = "subject";
            var items = new SessionStateItemCollection
            {
                [SessionHelper.SessionKey] = user,
                ["ExamSchoolAssignment:42"] = new List<ExamSchoolMappingRow>
                {
                    new ExamSchoolMappingRow { ExamId = 1, AttemptSchoolIds = new List<int> { 5 } }
                },
                ["TransferToken"] = "transfer",
                ["PasswordResetToken"] = "reset",
                ["__ControllerTempData"] = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                {
                    ["ResetNotice"] = "notice"
                }
            };

            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            using (var reader = new BinaryReader(stream))
            {
                items.Serialize(writer);
                stream.Position = 0;
                var restored = SessionStateItemCollection.Deserialize(reader);
                var restoredUser = (UserSessionModel)restored[SessionHelper.SessionKey];
                Assert.That(restoredUser.SecurityStamp, Is.EqualTo(user.SecurityStamp));
                Assert.That(restoredUser.VerifiedGoogleSubject, Is.EqualTo(user.VerifiedGoogleSubject));
                Assert.That(((List<ExamSchoolMappingRow>)restored["ExamSchoolAssignment:42"])[0].AttemptSchoolIds, Is.EqualTo(new[] { 5 }));
                Assert.That(restored["TransferToken"], Is.EqualTo("transfer"));
                Assert.That(restored["PasswordResetToken"], Is.EqualTo("reset"));
                Assert.That(((Dictionary<string, object>)restored["__ControllerTempData"])["ResetNotice"], Is.EqualTo("notice"));
            }
        }

        [TestCase(null)]
        [TestCase(-12)]
        public void LostHeartbeatDoesNotReleaseSessionOrRotateStamp(int? lastSeenMinutes)
        {
            var user = ActiveStudent();
            user.LastSeenAt = lastSeenMinutes.HasValue ? Now.AddMinutes(lastSeenMinutes.Value) : (DateTime?)null;
            var stamp = user.SecurityStamp;

            Assert.That(LoginDeviceGuardService.HasValidSession(user, Now, IdleTimeout), Is.True);
            Assert.That(user.SecurityStamp, Is.EqualTo(stamp));
        }

        [Test]
        public void SleepingTabCanResumeReceivingPendingAlertsWithoutExtendingIdleValidity()
        {
            var user = ActiveStudent();
            user.LastSeenAt = Now.AddMinutes(-17);
            var owner = SessionFor(user);
            var waiting = NewRequest(user);

            Assert.That(LoginDeviceGuardService.RecordPresence(user, owner, Now, IdleTimeout), Is.True);
            Assert.That(LoginDeviceGuardService.IsCurrent(waiting, user, Now, LoginTransferStatus.Pending), Is.True);
            Assert.That(waiting.Status, Is.EqualTo(LoginTransferStatus.Pending));
            Assert.That(LoginDeviceGuardService.TryConsume(waiting, user, Now), Is.False);
            Assert.That(user.LastSeenAt, Is.EqualTo(Now));
            Assert.That(user.ActiveSessionLastActivityAt, Is.EqualTo(Now.AddMinutes(-10)));
            Assert.That(LoginDeviceGuardService.RecordPresence(user, owner, Now.AddMinutes(10), IdleTimeout), Is.False);
        }

        [Test]
        public void IdleExpiryInvalidatesOwnerEvenWithRecentPresenceAndAllowsNewLogin()
        {
            var user = ActiveStudent();
            var old = SessionFor(user);
            user.ActiveSessionLastActivityAt = Now - IdleTimeout;
            user.LastSeenAt = Now.AddSeconds(-2);

            Assert.That(LoginDeviceGuardService.HasValidSession(user, Now, IdleTimeout), Is.False);
            Assert.That(LoginDeviceGuardService.MatchesSession(user, old, Now, IdleTimeout), Is.False);
            LoginDeviceGuardService.StartSession(user, Now);
            Assert.That(LoginDeviceGuardService.MatchesSession(user, old, Now, IdleTimeout), Is.False);
            Assert.That(LoginDeviceGuardService.MatchesSession(user, SessionFor(user), Now, IdleTimeout), Is.True);
        }

        [Test]
        public void PresenceThrottleIsSharedByTabsButDoesNotThrottleIdleRenewal()
        {
            var user = ActiveStudent();
            user.LastSeenAt = Now.AddSeconds(-5);
            var tabOne = SessionFor(user);
            var tabTwo = SessionFor(user);

            Assert.That(LoginDeviceGuardService.RecordPresence(user, tabOne, Now, IdleTimeout), Is.True);
            Assert.That(user.LastSeenAt, Is.EqualTo(Now.AddSeconds(-5)));
            Assert.That(user.ActiveSessionLastActivityAt, Is.EqualTo(Now.AddMinutes(-10)));

            Assert.That(LoginDeviceGuardService.RecordPresence(user, tabTwo, Now.AddSeconds(1), IdleTimeout, renewActivity: true), Is.True);
            Assert.That(user.LastSeenAt, Is.EqualTo(Now.AddSeconds(-5)));
            Assert.That(user.ActiveSessionLastActivityAt, Is.EqualTo(Now.AddSeconds(1)));

            Assert.That(LoginDeviceGuardService.RecordPresence(user, tabOne, Now.AddSeconds(55), IdleTimeout), Is.True);
            Assert.That(user.LastSeenAt, Is.EqualTo(Now.AddSeconds(55)));
            Assert.That(user.ActiveSessionLastActivityAt, Is.EqualTo(Now.AddSeconds(1)));
        }

        [TestCase("stamp")]
        [TestCase("idle")]
        [TestCase("role")]
        [TestCase("device")]
        public void RecentPresenceNeverSkipsSessionRevalidation(string reason)
        {
            var user = ActiveStudent();
            var old = SessionFor(user);
            user.LastSeenAt = Now.AddSeconds(-5);
            switch (reason)
            {
                case "stamp": user.SecurityStamp = "revoked"; break;
                case "idle": user.ActiveSessionLastActivityAt = Now - IdleTimeout; break;
                case "role": user.Role = UserRole.Teacher; break;
                case "device": LoginDeviceGuardService.StartSession(user, Now); break;
            }

            var presence = user.LastSeenAt;
            var activity = user.ActiveSessionLastActivityAt;
            Assert.That(LoginDeviceGuardService.RecordPresence(user, old, Now, IdleTimeout, renewActivity: true), Is.False);
            Assert.That(user.LastSeenAt, Is.EqualTo(presence));
            Assert.That(user.ActiveSessionLastActivityAt, Is.EqualTo(activity));
            if (reason == "device")
                Assert.That(LoginDeviceGuardService.RecordPresence(user, SessionFor(user), Now, IdleTimeout, renewActivity: true), Is.True);
        }

        [TestCase(UserRole.Student)]
        [TestCase(UserRole.Teacher)]
        public void WorkspaceActivityExtendsOnlyTheCurrentUnexpiredSession(UserRole role)
        {
            var user = ActiveStudent();
            user.Role = role;
            var session = SessionFor(user);

            Assert.That(LoginDeviceGuardService.RecordPresence(user, session, Now, IdleTimeout, renewActivity: true), Is.True);
            Assert.That(user.ActiveSessionLastActivityAt, Is.EqualTo(Now));
            Assert.That(user.SecurityStamp, Is.EqualTo(session.SecurityStamp));
            Assert.That(LoginDeviceGuardService.RecordPresence(user, session, Now + IdleTimeout, IdleTimeout, renewActivity: true), Is.False);
            Assert.That(user.ActiveSessionLastActivityAt, Is.EqualTo(Now));

            LoginDeviceGuardService.StartSession(user, Now.AddMinutes(21));
            Assert.That(LoginDeviceGuardService.RecordPresence(user, session, Now.AddMinutes(22), IdleTimeout, renewActivity: true), Is.False);
            Assert.That(user.ActiveSessionLastActivityAt, Is.EqualTo(Now.AddMinutes(21)));
        }

        [Test]
        public void AutomaticActivityRequiresAnOwnedLiveExamInTheStudentsSchool()
        {
            var student = ActiveStudent();
            var attempt = new ExamAttempt
            {
                Id = 0,
                StudentId = student.Id,
                Exam = new Exam { SchoolId = student.SchoolId },
                Status = ExamAttemptStatus.Doing,
                ExpiresAt = Now.AddMinutes(1)
            };
            var attempts = new[] { attempt }.AsQueryable();

            Assert.That(LoginDeviceGuardService.LiveExamAttempts(attempts, student, 0, Now).Single(), Is.SameAs(attempt));
            Assert.That(LoginDeviceGuardService.LiveExamAttempts(attempts, student, 1, Now).Any(), Is.False);
            Assert.That(LoginDeviceGuardService.LiveExamAttempts(attempts, student, 0, attempt.ExpiresAt).Any(), Is.False);
            attempt.StudentId++;
            Assert.That(LoginDeviceGuardService.LiveExamAttempts(attempts, student, 0, Now).Any(), Is.False);
            attempt.StudentId = student.Id;
            attempt.Exam.SchoolId = student.SchoolId + 1;
            Assert.That(LoginDeviceGuardService.LiveExamAttempts(attempts, student, 0, Now).Any(), Is.False);
            attempt.Exam.SchoolId = student.SchoolId;
            attempt.Status = ExamAttemptStatus.Submitted;
            Assert.That(LoginDeviceGuardService.LiveExamAttempts(attempts, student, 0, Now).Any(), Is.False);
            attempt.Status = ExamAttemptStatus.Doing;
            student.Role = UserRole.Teacher;
            Assert.That(LoginDeviceGuardService.LiveExamAttempts(attempts, student, 0, Now).Any(), Is.False);
        }

        [Test]
        public void RejectionDiagnosticsDistinguishMissingIdleAndRevokedSessions()
        {
            var user = ActiveStudent();
            var session = SessionFor(user);
            Assert.That(LoginDeviceGuardService.GetRejectionReason(user, session, Now, IdleTimeout), Is.Null);
            Assert.That(LoginDeviceGuardService.GetRejectionReason(user, null, Now, IdleTimeout), Is.EqualTo("MissingAspNetSession"));
            Assert.That(LoginDeviceGuardService.GetRejectionReason(user, session, Now + IdleTimeout, IdleTimeout), Is.EqualTo("IdleExpired"));
            user.Role = UserRole.Teacher;
            Assert.That(LoginDeviceGuardService.GetRejectionReason(user, session, Now, IdleTimeout), Is.EqualTo("RoleChanged"));
            user.Role = UserRole.Student;
            LoginDeviceGuardService.EndSession(user);
            Assert.That(LoginDeviceGuardService.GetRejectionReason(user, session, Now, IdleTimeout), Is.EqualTo("StampRevoked"));
        }

        [Test]
        public void PasswordResetRevokesTheOldSessionAndDoesNotBlockFreshLogin()
        {
            var user = ActiveStudent();
            user.UserLogins.Add(new UserLogin { Provider = AuthProviderType.Google });
            var revoked = SessionFor(user);
            var token = new PasswordResetToken();

            Assert.That(PasswordResetRules.ApplyPasswordReset(user, token, "Strong@123", "Strong@123", Now).IsSuccess, Is.True);
            Assert.That(user.ActiveSessionLastActivityAt, Is.EqualTo(Now.AddMinutes(-10)));
            Assert.That(LoginDeviceGuardService.HasValidSession(user, Now, IdleTimeout), Is.False);
            Assert.That(LoginDeviceGuardService.MatchesSession(user, revoked, Now, IdleTimeout), Is.False);
            LoginDeviceGuardService.StartSession(user, Now);
            Assert.That(LoginDeviceGuardService.MatchesSession(user, SessionFor(user), Now, IdleTimeout), Is.True);
        }

        [Test]
        public void ExplicitLogoutReleasesLockAndOldStampCannotReceiveAlerts()
        {
            var user = ActiveStudent();
            var old = SessionFor(user);
            LoginDeviceGuardService.EndSession(user);

            Assert.That(user.LastSeenAt, Is.Null);
            Assert.That(LoginDeviceGuardService.HasValidSession(user, Now, IdleTimeout), Is.False);
            LoginDeviceGuardService.StartSession(user, Now);
            Assert.That(LoginDeviceGuardService.RecordPresence(user, old, Now.AddSeconds(1), IdleTimeout), Is.False);
            Assert.That(user.LastSeenAt, Is.EqualTo(Now));
        }

        [Test]
        public void NewAttemptSupersedesOldOneAndTheWinnerCanBeConsumedOnlyOnce()
        {
            var user = ActiveStudent();
            var owner = SessionFor(user);
            var first = NewRequest(user);
            var latest = NewRequest(user);

            Assert.That(LoginDeviceGuardService.HasReservedTransfer(new[] { first }, user, Now), Is.False);
            LoginDeviceGuardService.Supersede(first, Now);
            Assert.That(LoginDeviceGuardService.TryDecide(first, user, Now, true, owner.UserId), Is.False);
            Assert.That(LoginDeviceGuardService.TryConsume(first, user, Now), Is.False);
            Assert.That(LoginDeviceGuardService.TryDecide(latest, user, Now, true, owner.UserId), Is.True);
            Assert.That(LoginDeviceGuardService.HasReservedTransfer(new[] { latest }, user, Now), Is.True);
            Assert.That(LoginDeviceGuardService.TryDecide(latest, user, Now, true, owner.UserId), Is.False);
            Assert.That(LoginDeviceGuardService.MatchesSession(user, owner, Now, IdleTimeout), Is.True);
            Assert.That(LoginDeviceGuardService.TryConsume(latest, user, Now), Is.True);
            Assert.That(LoginDeviceGuardService.TryConsume(latest, user, Now), Is.False);
            Assert.That(LoginDeviceGuardService.HasReservedTransfer(new[] { latest }, user, Now), Is.False);
            Assert.That(LoginDeviceGuardService.MatchesSession(user, owner, Now, IdleTimeout), Is.False);
        }

        [Test]
        public void DeniedAndExpiredRequestsCannotAuthorizeTransfer()
        {
            var user = ActiveStudent();
            var denied = NewRequest(user);
            var expired = NewRequest(user);
            expired.ExpiresAt = Now;

            Assert.That(LoginDeviceGuardService.TryDecide(denied, user, Now, false, user.Id), Is.True);
            Assert.That(LoginDeviceGuardService.GetBrowserState(denied, Now).Status, Is.EqualTo(LoginTransferStatus.Denied));
            Assert.That(LoginDeviceGuardService.TryConsume(denied, user, Now), Is.False);
            Assert.That(LoginDeviceGuardService.TryDecide(expired, user, Now, true, user.Id), Is.False);
            Assert.That(LoginDeviceGuardService.TryDecide(null, user, Now, true, user.Id), Is.False);
            Assert.That(LoginDeviceGuardService.GetBrowserState(expired, Now).Status, Is.EqualTo(LoginTransferStatus.Expired));
            Assert.That(LoginDeviceGuardService.GetBrowserState(null, Now).Status, Is.EqualTo(LoginTransferStatus.Expired));
        }

        [Test]
        public void VerifiedEmailCodeApprovesOnlyTheRequestWhereItWasSent()
        {
            var user = ActiveStudent();
            var owner = SessionFor(user);
            var first = NewRequest(user);
            var second = NewRequest(user);
            SetCode(first, "browser-a", "052471");
            SetCode(second, "browser-b", "047690");

            Assert.That(LoginDeviceGuardService.EvaluateCode(second, user, "browser-b", "052471", Now, 0).IsSuccess, Is.False);
            Assert.That(LoginDeviceGuardService.EvaluateCode(first, user, "browser-b", "052471", Now, 1).IsSuccess, Is.False);
            Assert.That(LoginDeviceGuardService.EvaluateCode(first, user, "browser-a", "052471", Now, 2).IsSuccess, Is.True);
            Assert.That(LoginDeviceGuardService.TryConsume(second, user, Now), Is.False);
            Assert.That(LoginDeviceGuardService.TryConsume(first, user, Now), Is.True);
            Assert.That(LoginDeviceGuardService.RecordPresence(user, owner, Now, IdleTimeout), Is.False);
        }

        [Test]
        public void VerificationCodeHasAnAttemptLimitAndRequiresAnIssuedUnexpiredCode()
        {
            var user = ActiveStudent();
            var waiting = NewRequest(user);
            Assert.That(LoginDeviceGuardService.EvaluateCode(waiting, user, "browser", "123456", Now, 0).IsSuccess, Is.False);
            SetCode(waiting, "browser", "123456");
            waiting.CodeSentAt = Now.AddMinutes(-10);
            Assert.That(LoginDeviceGuardService.EvaluateCode(waiting, user, "browser", "123456", Now, 0).IsSuccess, Is.False);
            SetCode(waiting, "browser", "123456");
            for (var i = 0; i < PasswordResetRules.MaxFailedAttempts; i++)
                Assert.That(LoginDeviceGuardService.EvaluateCode(waiting, user, "browser", "111111", Now, waiting.CodeFailedAttempts).IsSuccess, Is.False);
            Assert.That(LoginDeviceGuardService.EvaluateCode(waiting, user, "browser", "123456", Now, waiting.CodeFailedAttempts).IsSuccess, Is.False);
            Assert.That(waiting.Status, Is.EqualTo(LoginTransferStatus.Pending));
        }

        [Test]
        public void SupersededRequestsCountTowardTheSameUsersOtpCooldownAndAttemptBudget()
        {
            var user = ActiveStudent();
            var old = NewRequest(user);
            old.CodeSentAt = Now.AddSeconds(-30);
            old.CodeFailedAttempts = PasswordResetRules.MaxFailedAttempts;
            LoginDeviceGuardService.Supersede(old, Now);
            var next = NewRequest(user);
            var other = new LoginTransferRequest { UserId = user.Id + 1, CodeSentAt = Now, CodeFailedAttempts = 5 };
            var requests = new[] { old, next, other }.AsQueryable();
            var recent = LoginDeviceGuardService.RecentCodeRequests(requests, user.Id, Now).ToList();
            Assert.That(recent, Is.EqualTo(new[] { old }));
            Assert.That(PasswordResetRules.IsWithinResendCooldown(recent.Select(r => r.CodeSentAt).Max(), Now, out _), Is.True);
            SetCode(next, "next", "123456");
            Assert.That(LoginDeviceGuardService.EvaluateCode(next, user, "next", "123456", Now,
                recent.Sum(r => r.CodeFailedAttempts)).IsSuccess, Is.False);
            Assert.That(LoginDeviceGuardService.RecentCodeRequests(requests, user.Id, Now.AddMinutes(10)), Is.Empty);
        }

        [Test]
        public void LoginHelpNotifiesTeachersAssignedToTheClassRegardlessOfSubject()
        {
            var schoolClass = new SchoolClass { Id = 61, SchoolId = 5 };
            var teacher = new AppUser { Id = 10, Role = UserRole.Teacher, SchoolId = 5, SubjectId = 1, IsActive = true };
            var otherTeacher = new AppUser { Id = 11, Role = UserRole.Teacher, SchoolId = 5, SubjectId = 2, IsActive = true };
            var absentTeacher = new AppUser { Id = 12, Role = UserRole.Teacher, SchoolId = 5, IsActive = false };
            var foreignTeacher = new AppUser { Id = 13, Role = UserRole.Teacher, SchoolId = 6, IsActive = true };
            var admin = new AppUser { Id = 14, Role = UserRole.Admin, SchoolId = 5, IsActive = true };
            var assignments = new[]
            {
                Assignment(teacher, schoolClass, 2),
                Assignment(teacher, schoolClass, 3),
                Assignment(otherTeacher, schoolClass, 2),
                Assignment(absentTeacher, schoolClass, 2),
                Assignment(foreignTeacher, schoolClass, 2),
                Assignment(admin, schoolClass, 2),
                Assignment(otherTeacher, new SchoolClass { Id = 62, SchoolId = 5 }, 2),
                Assignment(new AppUser { Id = 15, Role = UserRole.Teacher, SchoolId = 5, IsActive = true }, schoolClass, 2, false)
            }.AsQueryable();

            Assert.That(LoginDeviceGuardService.AssignedTeacherIds(assignments, 5, 61), Is.EquivalentTo(new[] { 10, 11 }));
            Assert.That(LoginDeviceGuardService.AssignedTeacherIds(assignments, 6, 61), Is.Empty);
            Assert.That(LoginDeviceGuardService.AssignedTeacherIds(assignments, 5, 62), Is.EqualTo(new[] { 11 }));
            schoolClass.IsActive = false;
            Assert.That(LoginDeviceGuardService.AssignedTeacherIds(assignments, 5, 61), Is.Empty);
        }

        private static TeacherClassAssignment Assignment(AppUser teacher, SchoolClass schoolClass, int subjectId, bool active = true)
        {
            return new TeacherClassAssignment
            {
                TeacherId = teacher.Id, Teacher = teacher, ClassId = schoolClass.Id, SchoolClass = schoolClass,
                SubjectId = subjectId, IsActive = active
            };
        }

        [TestCase(UserRole.Admin, 5, true, UserRole.Student, false)]
        [TestCase(UserRole.Admin, null, true, UserRole.Student, false)]
        [TestCase(UserRole.Teacher, 5, false, UserRole.Student, false)]
        [TestCase(UserRole.Teacher, 8, true, UserRole.Student, false)]
        [TestCase(UserRole.Teacher, null, true, UserRole.Student, false)]
        [TestCase(UserRole.Teacher, 5, true, UserRole.Teacher, false)]
        [TestCase(UserRole.Teacher, 5, true, UserRole.Admin, false)]
        [TestCase(UserRole.Teacher, 5, true, UserRole.Student, true)]
        public void EndingASessionIsRestrictedToAssignedSameSchoolTeachers(UserRole role, int? schoolId,
            bool assigned, UserRole targetRole, bool allowed)
        {
            var user = ActiveStudent();
            user.Role = targetRole;
            var actor = new UserSessionModel { Role = role, SchoolId = schoolId };
            Assert.That(LoginDeviceGuardService.CanTeacherEndSession(user, actor, assigned), Is.EqualTo(allowed));
        }

        [Test]
        public async Task TeacherEndsOldSessionAndInstructsAllWaitingBrowsersToSignInAfresh()
        {
            var user = ActiveStudent();
            var old = SessionFor(user);
            var pending = NewRequest(user);
            var otherPending = NewRequest(user);
            var approved = NewRequest(user);
            approved.Status = LoginTransferStatus.Approved;

            LoginDeviceGuardService.EndStudentSession(user, new[] { pending, otherPending, approved }, Now, 29);

            Assert.That(LoginDeviceGuardService.HasValidSession(user, Now, IdleTimeout), Is.False);
            foreach (var cancelled in new[] { pending, otherPending, approved })
            {
                var state = LoginDeviceGuardService.GetBrowserState(cancelled, Now);
                Assert.That(state.Status, Is.EqualTo(LoginTransferStatus.SessionEnded));
                Assert.That(state.CanSendCode, Is.False);
                Assert.That(state.TeacherHelpDeclined, Is.False);
                Assert.That(cancelled.DecidedByUserId, Is.EqualTo(29));
                Assert.That(LoginDeviceGuardService.TryConsume(cancelled, user, Now), Is.False);
            }
            var guard = new LoginDeviceGuardService(null);
            var freshAttempt = new LoginDeviceAttempt();
            Assert.That(await guard.GuardAsync(user, freshAttempt, AuthProviderType.Local), Is.True);
            Assert.That(freshAttempt.Token, Is.Null);
            Assert.That(LoginDeviceGuardService.TryConsume(pending, user, Now), Is.False);
            var freshNow = DateTime.UtcNow;
            Assert.That(LoginDeviceGuardService.MatchesSession(user, old, freshNow, IdleTimeout), Is.False);
            Assert.That(LoginDeviceGuardService.MatchesSession(user, SessionFor(user), freshNow, IdleTimeout), Is.True);
        }

        [Test]
        public void HelpRetryDoesNotDuplicateNotificationAndTeacherDenialDoesNotEndOwnerSession()
        {
            var user = ActiveStudent();
            var owner = SessionFor(user);
            var request = NewRequest(user);
            Assert.That(LoginDeviceGuardService.IsOpenTeacherHelp(request, user, Now), Is.False);

            LoginDeviceGuardService.RequestTeacherHelp(request, Now);
            LoginDeviceGuardService.RequestTeacherHelp(request, Now.AddSeconds(1));
            Assert.That(request.TeacherHelpRequestedAt, Is.EqualTo(Now));
            Assert.That(LoginDeviceGuardService.IsOpenTeacherHelp(request, user, Now), Is.True);
            Assert.That(LoginDeviceGuardService.TryConsume(request, user, Now), Is.False);
            Assert.That(LoginDeviceGuardService.MatchesSession(user, owner, Now, IdleTimeout), Is.True);

            LoginDeviceGuardService.DenyTeacherHelp(request, Now, 28);
            Assert.That(request.TeacherHelpDeniedByUserId, Is.EqualTo(28));
            Assert.That(LoginDeviceGuardService.IsOpenTeacherHelp(request, user, Now), Is.False);
            Assert.That(request.Status, Is.EqualTo(LoginTransferStatus.Pending));
            var state = LoginDeviceGuardService.GetBrowserState(request, Now);
            Assert.That(state.Status, Is.EqualTo(LoginTransferStatus.Pending));
            Assert.That(state.TeacherHelpDeclined, Is.True);
            Assert.That(LoginDeviceGuardService.TryConsume(request, user, Now), Is.False);
            Assert.That(LoginDeviceGuardService.MatchesSession(user, owner, Now, IdleTimeout), Is.True);
        }

        [Test]
        public async Task SignalRUsesOnlyTheCurrentStampGroupAndDoesNotExtendValidity()
        {
            var user = ActiveStudent();
            var oldSession = SessionFor(user);
            user.Username = "hsA";
            var oldGroup = LoginAlertTicket.AuthorizedGroup(user, oldSession, user.Username, Now);
            Assert.That(oldGroup, Does.StartWith("u:42:"));
            Assert.That(LoginAlertTicket.AuthorizedGroup(user, oldSession, "another-user", Now), Is.Null);
            Assert.That(LoginAlertTicket.AuthorizedGroup(user, oldSession, user.Username, Now.AddMinutes(20)), Is.Null);

            LoginDeviceGuardService.StartSession(user, Now);
            Assert.That(LoginAlertTicket.AuthorizedGroup(user, oldSession, user.Username, Now), Is.Null);
            var targets = new List<string>();
            Func<string, Task> send = group => { targets.Add(group); return Task.CompletedTask; };
            await SignalRLoginAlertNotifier.PublishForCurrentSessionAsync(user, Now.AddMinutes(1), send);
            await SignalRLoginAlertNotifier.PublishForCurrentSessionAsync(user, Now.AddMinutes(30), send);
            Assert.That(targets, Is.EqualTo(new[] { LoginAlertTicket.AuthorizedGroup(user, SessionFor(user), user.Username, Now) }));
            Assert.That(targets, Does.Not.Contain(oldGroup));
            Assert.That(user.ActiveSessionLastActivityAt, Is.EqualTo(Now));
        }

        [Test]
        public void VerifiedActivityRenewsFormsCookieBeforeItCanExpireAheadOfTheServerSession()
        {
            var now = Now.ToLocalTime();
            var healthy = new FormsAuthenticationTicket(1, "student", now, now.AddMinutes(30), false, "");
            var expiring = new FormsAuthenticationTicket(1, "student", now.AddMinutes(-11), now.AddMinutes(19), false, "");
            var expired = new FormsAuthenticationTicket(1, "student", now.AddMinutes(-31), now.AddMinutes(-1), false, "");

            Assert.That(SessionHelper.NeedsAuthCookieRenewal(healthy, "student", now, IdleTimeout), Is.False);
            Assert.That(SessionHelper.NeedsAuthCookieRenewal(expiring, "student", now, IdleTimeout), Is.True);
            Assert.That(SessionHelper.NeedsAuthCookieRenewal(expired, "student", now, IdleTimeout), Is.True);
            Assert.That(SessionHelper.NeedsAuthCookieRenewal(null, "student", now, IdleTimeout), Is.True);
            Assert.That(SessionHelper.NeedsAuthCookieRenewal(healthy, "other-student", now, IdleTimeout), Is.True);
        }

        [Test]
        public void SigningOutResetsBothPrincipalsForTokensRenderedInTheSameRequest()
        {
            var threadPrincipal = Thread.CurrentPrincipal;
            using (var writer = new StringWriter())
            {
                var context = new HttpContext(new HttpRequest("", "http://localhost/Account/Login", ""), new HttpResponse(writer));
                var now = DateTime.Now;
                var ticket = new FormsAuthenticationTicket(1, "student", now, now.AddMinutes(30), false, "");
                var signedIn = new GenericPrincipal(new FormsIdentity(ticket), new[] { "Student" });
                context.User = signedIn;
                Thread.CurrentPrincipal = signedIn;
                try
                {
                    SessionHelper.ResetRequestPrincipal(context);

                    Assert.That(context.User.Identity.IsAuthenticated, Is.False);
                    Assert.That(context.User.Identity.Name, Is.Empty);
                    Assert.That(context.User.IsInRole("Student"), Is.False);
                    Assert.That(Thread.CurrentPrincipal, Is.SameAs(context.User));
                }
                finally
                {
                    Thread.CurrentPrincipal = threadPrincipal;
                }
            }
        }

        [Test]
        public void ConnectionTicketsRejectTamperingAndExpire()
        {
            var now = DateTime.UtcNow;
            var original = SessionFor(ActiveStudent());
            var ticket = LoginAlertTicket.Issue(original);
            Assert.That(LoginAlertTicket.TryRead(ticket, now, out var parsed), Is.True);
            Assert.That(parsed.SecurityStamp, Is.EqualTo(original.SecurityStamp));
            Assert.That(LoginAlertTicket.TryRead(ticket, now.AddMinutes(3), out _), Is.False);
            Assert.That(LoginAlertTicket.TryRead("not-a-ticket", now, out _), Is.False);
        }

        [Test]
        public void RecoveryMasksTheLinkedEmailBeforeRenderingOnTheNewDevice()
        {
            Assert.That(LoginDeviceGuardService.MaskEmail("student@example.test"), Is.EqualTo("s***@example.test"));
            Assert.That(LoginDeviceGuardService.MaskEmail(null), Is.Null);
        }

        private static AppUser ActiveStudent()
        {
            var user = new AppUser { Id = 42, Role = UserRole.Student, SchoolId = 5, ClassId = 6 };
            LoginDeviceGuardService.StartSession(user, Now.AddMinutes(-10));
            return user;
        }

        private static UserSessionModel SessionFor(AppUser user)
        {
            return new UserSessionModel { UserId = user.Id, Role = user.Role, SecurityStamp = user.SecurityStamp };
        }

        private static LoginTransferRequest NewRequest(AppUser user)
        {
            return new LoginTransferRequest { User = user, UserId = user.Id, ExpectedStamp = user.SecurityStamp, ExpiresAt = Now.AddMinutes(5) };
        }

        private static void SetCode(LoginTransferRequest request, string token, string code)
        {
            request.CodeHash = LoginDeviceGuardService.HashCode(token, code);
            request.CodeSentAt = Now;
        }
    }
}
