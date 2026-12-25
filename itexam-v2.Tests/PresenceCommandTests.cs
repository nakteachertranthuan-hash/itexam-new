using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Infrastructure.Interception;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Session;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    [NonParallelizable]
    public class PresenceCommandTests
    {
        [Test]
        public async Task CountsSqlCommandsForPingAutosaveAndProtectedGet()
        {
            var sql = LocalSql();
            new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient")
            }).Update();

            var session = new TestSession();
            int attemptId, questionId;
            using (var db = OpenContext(sql.ConnectionString))
            {
                var student = await db.Users.SingleAsync(u => u.Username == "hs_khoi6");
                var exam = await db.Exams.SingleAsync();
                exam.SchoolId = student.SchoolId;
                LoginDeviceGuardService.StartSession(student, DateTime.UtcNow.AddMinutes(-1));
                student.LastSeenAt = DateTime.UtcNow.AddSeconds(-5);
                await db.SaveChangesAsync();
                session.Current = SessionFor(student);
                var start = await Workflow(db, session).StartOrResumeAttemptAsync(exam.Id);
                Assert.That(start.IsSuccess, Is.True, start.Message);
                attemptId = start.Data.AttemptId;
                questionId = await db.ExamAttemptAnswers.Where(a => a.AttemptId == attemptId)
                    .Select(a => a.QuestionId).FirstAsync();
            }

            var counter = new CommandCounter();
            DbInterception.Add(counter);
            try
            {
                using (var db = OpenContext(sql.ConnectionString))
                {
                    var state = await new LoginDeviceGuardService(db).PingAsync(session.Current);
                    Assert.That(state, Is.Not.Null);
                    Assert.That(state.RenewAuthCookie, Is.False);
                    counter.Check("SessionPing (recent presence, passive)", 2, 0);
                }
                using (var db = OpenContext(sql.ConnectionString))
                {
                    var state = await new LoginDeviceGuardService(db).PingAsync(session.Current, examAttemptId: attemptId);
                    Assert.That(state, Is.Not.Null);
                    Assert.That(state.RenewAuthCookie, Is.True);
                    counter.Check("SessionPing (live exam, renewing idle)", 4, 1);
                }
                using (var authDb = OpenContext(sql.ConnectionString))
                using (var actionDb = OpenContext(sql.ConnectionString))
                {
                    var verified = new AuthVerificationService(authDb, session).VerifyActiveSession(
                        forceDbCheck: true, requireCompletedProfile: true);
                    Assert.That(verified.IsSuccess, Is.True, verified.Message);
                    var result = await Workflow(actionDb, session).SaveSingleAnswerAsync(
                        new SaveAnswerInputModel { AttemptId = attemptId, QuestionId = questionId, StudentAnswerJson = "{}", ExpectedAnswerRevision = 0 },
                        verified.Data);
                    Assert.That(result.IsSuccess, Is.True, result.Message);
                    counter.Check("Exam/SaveAnswer (auth + action)", 4, 2);
                }
                using (var authDb = OpenContext(sql.ConnectionString))
                using (var actionDb = OpenContext(sql.ConnectionString))
                {
                    var verified = new AuthVerificationService(authDb, session).VerifyActiveSession(
                        forceDbCheck: true, requireCompletedProfile: true);
                    Assert.That(verified.IsSuccess, Is.True, verified.Message);
                    var result = await Workflow(actionDb, session).GetRemainingTimeAsync(attemptId, session.Current);
                    Assert.That(result.IsSuccess, Is.True, result.Message);
                    counter.Check("Exam/RemainingTime (protected GET, auth + action)", 3, 1);
                }
            }
            finally
            {
                DbInterception.Remove(counter);
            }
        }

        [Test]
        public async Task TeacherSecondDeviceCreatesPendingTransferBeforeTheSixtyMinuteCutoff()
        {
            var sql = LocalSql();
            sql.InitialCatalog += "_Guard";
            new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient")
            }).Update();

            using (var db = OpenContext(sql.ConnectionString))
            using (var transaction = db.Database.BeginTransaction())
            {
                var guard = new LoginDeviceGuardService(db);
                int id = await db.Users.Where(u => u.Username == "gv_tinhoc").Select(u => u.Id).SingleAsync();
                var teacher = await guard.LockUserAsync(id);
                LoginDeviceGuardService.StartSession(teacher, DateTime.UtcNow.AddMinutes(-59));
                string originalStamp = teacher.SecurityStamp;
                var attempt = new LoginDeviceAttempt();

                Assert.That(await guard.GuardAsync(teacher, attempt, AuthProviderType.Local), Is.False);
                Assert.That(attempt.Token, Is.Not.Null.And.Not.Empty);
                Assert.That(teacher.SecurityStamp, Is.EqualTo(originalStamp));
                await db.SaveChangesAsync();

                var transfer = await db.LoginTransferRequests.SingleAsync(r => r.UserId == id);
                Assert.That(transfer.Status, Is.EqualTo(LoginTransferStatus.Pending));
                Assert.That(transfer.ExpectedStamp, Is.EqualTo(originalStamp));
                Assert.That(LoginDeviceGuardService.TryConsume(transfer, teacher, DateTime.UtcNow), Is.False);
                transaction.Commit();
            }
        }

        private static SqlConnectionStringBuilder LocalSql()
        {
            var configured = Environment.GetEnvironmentVariable("ITEXAM_PRESENCE_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured))
                Assert.Ignore("Set ITEXAM_PRESENCE_TEST_SQL for a fresh local SQL Server database.");

            var sql = new SqlConnectionStringBuilder(configured);
            bool isPrivateLocalDb = string.Equals(sql.DataSource, @"(localdb)\ITExam_CI", StringComparison.OrdinalIgnoreCase)
                && sql.IntegratedSecurity;
            bool isLoopback = sql.DataSource.StartsWith("127.0.0.1,", StringComparison.Ordinal)
                && int.TryParse(sql.DataSource.Substring("127.0.0.1,".Length), out int port)
                && port > 0 && port <= 65535;
            Assert.That(isPrivateLocalDb || isLoopback, Is.True, "SQL test database must be local.");
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_Presence_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);
            return sql;
        }

        private static ItExamDbContext OpenContext(string connectionString)
        {
            var db = new ItExamDbContext();
            db.Database.Connection.ConnectionString = connectionString;
            return db;
        }

        private static ExamWorkflowService Workflow(ItExamDbContext db, TestSession session) =>
            new ExamWorkflowService(db, new AuthVerificationService(db, session), new QuestionStrategyFactory());

        private static UserSessionModel SessionFor(AppUser user) => new UserSessionModel
        {
            UserId = user.Id, Role = user.Role, Username = user.Username, SchoolId = user.SchoolId, SecurityStamp = user.SecurityStamp
        };

        private sealed class TestSession : ISessionHelper
        {
            public UserSessionModel Current { get; set; }
            public UserSessionModel GetCurrentSession() => Current;
            public void SetSession(UserSessionModel sessionModel) => Current = sessionModel;
            public void SetAuthCookie(UserSessionModel session) { }
            public void RenewAuthCookie(string username, TimeSpan minimumLifetime) { }
            public void ClearSession() => Current = null;
        }

        private sealed class CommandCounter : DbCommandInterceptor
        {
            private readonly List<string> _commands = new List<string>();
            public override void NonQueryExecuting(DbCommand command, DbCommandInterceptionContext<int> context) => _commands.Add(command.CommandText);
            public override void ScalarExecuting(DbCommand command, DbCommandInterceptionContext<object> context) => _commands.Add(command.CommandText);
            public override void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> context) => _commands.Add(command.CommandText);

            public void Check(string operation, int total, int writes)
            {
                int actualWrites = _commands.Count(sql => sql.IndexOf("UPDATE ", StringComparison.OrdinalIgnoreCase) >= 0);
                TestContext.Progress.WriteLine($"{operation}: {_commands.Count} commands, {actualWrites} updates");
                Assert.That(_commands.Count, Is.EqualTo(total), operation);
                Assert.That(actualWrites, Is.EqualTo(writes), operation);
                _commands.Clear();
            }
        }
    }
}
