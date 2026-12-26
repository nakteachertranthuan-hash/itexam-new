using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Hosting;
using System.Web.Helpers;
using System.Web.Mvc;
using System.Web.Mvc.Async;
using System.Web.Routing;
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
using itexam_v2.Controllers;
using itexam_v2.Filters;
using itexam_v2.Helpers.Session;
using itexam_v2.Helpers.Security;
using itexam_v2.Models.Auth;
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
        public async Task SyncAuthorizationAndAsyncServiceHaveEquivalentSqlAndRevocationRules()
        {
            var sql = LocalSql();
            sql.InitialCatalog += "_AuthParity";
            new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient")
            }).Update();

            foreach (var scenario in new[] { "valid", "cached", "revoked", "cached-revoked", "role", "locked", "expired", "incomplete", "incomplete-allowed" })
            {
                var results = new List<string>();
                foreach (bool useAsync in new[] { false, true })
                {
                    var session = new TestSession();
                    using (var setup = OpenContext(sql.ConnectionString))
                    {
                        var user = setup.Users.Include(u => u.SchoolClass).Single(u => u.Username == "hs_khoi6");
                        var schoolClass = setup.Classes.Single(c => c.ClassName == "6A1");
                        user.ClassId = schoolClass.Id;
                        user.SchoolId = schoolClass.SchoolId;
                        user.Role = UserRole.Student;
                        user.IsActive = true;
                        LoginDeviceGuardService.StartSession(user, DateTime.UtcNow.AddMinutes(scenario == "expired" ? -1440 : -1));
                        session.Current = SessionFor(user);
                        session.Current.IsProfileCompleted = true;
                        session.Current.LastVerifiedAt = DateTime.Now;
                        if (scenario == "revoked" || scenario == "cached-revoked") user.SecurityStamp = Guid.NewGuid().ToString("N");
                        if (scenario == "role") user.Role = UserRole.Teacher;
                        if (scenario == "locked") user.IsActive = false;
                        if (scenario.StartsWith("incomplete")) user.ClassId = null;
                        setup.SaveChanges();
                    }

                    bool force = !scenario.StartsWith("cached");
                    bool require = scenario != "incomplete-allowed";
                    var counter = new CommandCounter();
                    DbInterception.Add(counter);
                    try
                    {
                        using (var db = OpenContext(sql.ConnectionString))
                        {
                            var service = new AuthVerificationService(db, session);
                            var result = useAsync
                                ? await service.VerifyActiveSessionAsync(force, require)
                                : service.VerifyActiveSession(force, require);
                            Assert.That(counter.AllAsyncFlagsAre(useAsync), Is.True, scenario + " EF command mode");
                            if (scenario == "valid" || scenario.StartsWith("incomplete"))
                                Assert.That(counter.ContainsCredentialColumns, Is.False, "session profile lookup must not select credential columns");
                            results.Add(result.IsSuccess + "|" + result.VerifyStatus + "|" + result.Message + "|" +
                                (session.Current == null ? "cleared" : session.Current.IsProfileCompleted.ToString()) +
                                "|" + counter.Count + "|" + counter.Writes);
                            bool expectedAllowed = scenario == "valid" || scenario == "cached" || scenario == "incomplete-allowed";
                            Assert.That(result.IsSuccess, Is.EqualTo(expectedAllowed), scenario);
                            if (expectedAllowed || scenario == "incomplete")
                            {
                                Assert.That(session.Current, Is.Not.Null, scenario);
                                if (scenario != "cached") Assert.That(session.Current.SchoolName, Is.Not.Null);
                            }
                            else Assert.That(session.Current, Is.Null, scenario);
                        }
                    }
                    finally { DbInterception.Remove(counter); }
                }
                Assert.That(results[0], Is.EqualTo(results[1]), scenario);
                TestContext.Progress.WriteLine(scenario + ": sync/async authorization status and SQL command count match: " + results[0]);
            }
        }

        [Test]
        public async Task AdmittedLocalLoginAtomicallyUpgradesLegacyHashAndRejectsRacingPasswordReset()
        {
            var sql = LocalSql();
            sql.InitialCatalog += "_HashUpgrade";
            new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient")
            }).Update();
            const string password = "synthetic-legacy-password";
            var legacyHash = PasswordHasherHelper.HashSecret(password, 10000);
            var replacement = PasswordHasherHelper.HashSecret("synthetic-new-password", 10000);
            int userId;
            using (var setup = OpenContext(sql.ConnectionString))
                userId = setup.Users.Where(u => u.Username == "hs_khoi6").Select(u => u.Id).Single();

            foreach (var scenario in new[] { "wrong", "blocked", "inactive", "activation", "race", "admitted", "already-current" })
            {
                string startingHash;
                using (var setup = OpenContext(sql.ConnectionString))
                {
                    var user = setup.Users.Single(u => u.Id == userId);
                    if (scenario != "already-current") user.PasswordHash = legacyHash;
                    startingHash = user.PasswordHash;
                    user.IsActive = scenario != "inactive";
                    user.ActivationCodeHash = scenario == "activation" ? AccountActivation.HashCode("ABCDE-23456") : null;
                    if (scenario == "blocked") LoginDeviceGuardService.StartSession(user, DateTime.UtcNow.AddMinutes(-1));
                    else LoginDeviceGuardService.EndSession(user);
                    setup.SaveChanges();
                }

                var session = new TestSession();
                var racer = scenario == "race" ? new HashResetAtRowLock(sql.ConnectionString, userId, replacement) : null;
                if (racer != null) DbInterception.Add(racer);
                try
                {
                    using (var db = OpenContext(sql.ConnectionString))
                    {
                        var service = new AccountOrchestratorService(db, session,
                            new AuthProviderFactory(), new AuthVerificationService(db, session));
                        var result = await service.SignInLocalAsync(new LoginViewModel
                        {
                            UsernameOrEmail = "hs_khoi6",
                            Password = scenario == "wrong" ? password + "-wrong" : password
                        }, new LoginDeviceAttempt());
                        bool admitted = scenario == "admitted" || scenario == "already-current";
                        Assert.That(result.IsSuccess, Is.EqualTo(admitted), scenario);
                        Assert.That(session.Current != null, Is.EqualTo(admitted), scenario);
                    }
                }
                finally { if (racer != null) DbInterception.Remove(racer); }
                if (racer != null) Assert.That(racer.Fired, Is.True, "race must exercise hash replacement before locked read");

                using (var verify = OpenContext(sql.ConnectionString))
                {
                    var persisted = verify.Users.AsNoTracking().Single(u => u.Id == userId);
                    if (scenario == "admitted")
                    {
                        Assert.That(persisted.PasswordHash, Does.StartWith(PasswordHasherHelper.CurrentIterations + "."));
                        Assert.That(PasswordHasherHelper.VerifyPassword(password, persisted.PasswordHash), Is.True);
                        Assert.That(persisted.PasswordHash, Is.Not.EqualTo(legacyHash));
                        Assert.That(persisted.ActiveSessionStamp, Is.EqualTo(session.Current.SecurityStamp));
                    }
                    else Assert.That(persisted.PasswordHash, Is.EqualTo(scenario == "race" ? replacement : startingHash), scenario);
                }
            }
        }

        // Simulates a concurrent password reset between the untracked credential
        // projection and the row-lock read, using an independent SQL connection.
        private sealed class HashResetAtRowLock : DbCommandInterceptor
        {
            private readonly string _cs;
            private readonly int _id;
            private readonly string _hash;
            public bool Fired;
            public HashResetAtRowLock(string cs, int id, string hash) { _cs = cs; _id = id; _hash = hash; }
            public override void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> context)
            {
                if (Fired || !command.CommandText.Contains("SELECT Id FROM dbo.Users WITH (UPDLOCK, ROWLOCK)")) return;
                Fired = true;
                using (var cn = new SqlConnection(_cs))
                using (var reset = cn.CreateCommand())
                {
                    cn.Open();
                    reset.CommandText = "UPDATE dbo.Users SET PasswordHash=@hash, SecurityStamp=@stamp WHERE Id=@id";
                    reset.Parameters.AddWithValue("@hash", _hash);
                    reset.Parameters.AddWithValue("@stamp", Guid.NewGuid().ToString("N"));
                    reset.Parameters.AddWithValue("@id", _id);
                    Assert.That(reset.ExecuteNonQuery(), Is.EqualTo(1));
                }
            }
        }

        [Test]
        public void IdentityLookupPlanMeasuresSyntheticReadsBeforeAnyIndexChange()
        {
            var sql = LocalSql();
            sql.InitialCatalog += "_IdentityPlan";
            new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient")
            }).Update();

            // Scope is the existing private SQL-test guard + the new disposable
            // catalog. All inserted rows are synthetic, no password/hash/file data.
            using (var cn = new SqlConnection(sql.ConnectionString))
            {
                cn.Open();
                using (var setup = cn.CreateCommand())
                {
                    setup.CommandText = "SELECT COUNT(*) FROM dbo.Users WHERE Username LIKE 'Perf.G3.%'";
                    Assert.That(Convert.ToInt32(setup.ExecuteScalar()), Is.EqualTo(0), "fixture must be fresh");
                    setup.CommandText = @"
                        INSERT dbo.Users (Username, Email, FullName, Role, SecurityStamp, IsActive, CreatedAt, GoogleLinkPromptHandled)
                        SELECT N'Perf.G3.' + RIGHT('0000' + CONVERT(varchar(5), n), 4),
                            N'Perf.G3.' + RIGHT('0000' + CONVERT(varchar(5), n), 4) + N'@example.test',
                            N'Synthetic lookup fixture', @role, REPLACE(CONVERT(varchar(36), NEWID()), '-', ''), 1, GETUTCDATE(), 0
                        FROM (SELECT TOP (4096) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n
                              FROM sys.all_objects a CROSS JOIN sys.all_objects b) source;
                        INSERT dbo.Users (Username, Email, FullName, Role, SecurityStamp, IsActive, CreatedAt, GoogleLinkPromptHandled)
                        VALUES (N'Perf.G3.Collision@example.test', N'Perf.G3.CollisionOther@example.test', N'Synthetic collision fixture',
                                  @role, REPLACE(CONVERT(varchar(36), NEWID()), '-', ''), 1, GETUTCDATE(), 0),
                               (N'Perf.G3.Collision', N'Perf.G3.Collision@example.test', N'Synthetic collision fixture',
                                  @role, REPLACE(CONVERT(varchar(36), NEWID()), '-', ''), 1, GETUTCDATE(), 0);";
                    setup.Parameters.AddWithValue("@role", (int)UserRole.Student);
                    Assert.That(setup.ExecuteNonQuery(), Is.EqualTo(4098));
                    setup.Parameters.Clear();
                    setup.CommandText = "SELECT CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation'))";
                    var collation = Convert.ToString(setup.ExecuteScalar());
                    setup.CommandText = "SELECT COUNT(*) FROM dbo.Users a JOIN dbo.Users b ON LOWER(a.Username) = LOWER(b.Email) AND a.Id <> b.Id WHERE a.Username LIKE 'Perf.G3.%'";
                    int crossAlias = Convert.ToInt32(setup.ExecuteScalar());
                    Assert.That(crossAlias, Is.EqualTo(1));
                    TestContext.Progress.WriteLine("Identity plan fixture: 4098 synthetic rows, collation=" + collation +
                        ", cross-username/email ambiguity count=" + crossAlias + ". No account identifiers printed.");
                }

                const string lookup = "perf.g3.4096";
                var lower = MeasureLookup(cn, "LOWER(Username) = @identifier OR LOWER(Email) = @identifier", lookup);
                var direct = MeasureLookup(cn, "Username = @identifier OR Email = @identifier", lookup);
                Assert.That(lower.Id.HasValue, Is.True, "legacy LOWER predicate must locate mixed-case fixture");
                Assert.That(lower.Reads, Is.GreaterThan(0), "actual logical reads required, not an estimated plan");
                Assert.That(direct.Reads, Is.GreaterThan(0));
                // Direct equality is only a measured alternative. Case-sensitive
                // deployments may not match it; never ship it as a collation-blind fix.
                TestContext.Progress.WriteLine("Identity lookup LOWER actual logical reads=" + lower.Reads +
                    ", ops=" + lower.Ops + "; direct actual reads=" + direct.Reads + ", ops=" + direct.Ops +
                    "; same matched id=" + (lower.Id == direct.Id) + ". Synthetic only; no index was created.");
                using (var indexes = cn.CreateCommand())
                {
                    indexes.CommandText = @"SELECT t.name, COUNT(*) FROM sys.indexes i JOIN sys.tables t ON i.object_id=t.object_id
                        WHERE i.index_id > 0 AND t.name IN ('Users','ExamAttempts','ExamAttemptAnswers','PracticeDriveJobs','ExamPracticeCaptureJobs')
                        GROUP BY t.name ORDER BY t.name";
                    using (var reader = indexes.ExecuteReader())
                        while (reader.Read()) TestContext.Progress.WriteLine("Existing indexes " + reader.GetString(0) + ": " + reader.GetInt32(1));
                }
            }
        }

        private sealed class LookupMeasurement
        {
            public int? Id;
            public int Reads;
            public string Ops;
        }

        private static LookupMeasurement MeasureLookup(SqlConnection cn, string predicate, string identifier)
        {
            var messages = new List<string>();
            SqlInfoMessageEventHandler handler = (_, args) => messages.Add(args.Message);
            cn.InfoMessage += handler;
            var measurement = new LookupMeasurement();
            try
            {
                using (var query = cn.CreateCommand())
                {
                    // predicate is a closed test-only constant, identifier is a
                    // parameter. STATISTICS XML gives an actual executed plan.
                    query.CommandText = "SET STATISTICS IO ON; SET STATISTICS XML ON; SELECT TOP (1) Id FROM dbo.Users WHERE " +
                        predicate + "; SET STATISTICS XML OFF; SET STATISTICS IO OFF;";
                    query.Parameters.Add("@identifier", System.Data.SqlDbType.NVarChar, 150).Value = identifier;
                    using (var reader = query.ExecuteReader())
                    {
                        while (reader.Read()) measurement.Id = reader.GetInt32(0);
                        Assert.That(reader.NextResult(), Is.True, "actual XML plan expected");
                        Assert.That(reader.Read(), Is.True);
                        string xml = string.Equals(reader.GetDataTypeName(0), "xml", StringComparison.OrdinalIgnoreCase)
                            ? reader.GetSqlXml(0).Value : Convert.ToString(reader.GetValue(0));
                        Assert.That(xml, Does.Contain("RunTimeCountersPerThread"), "actual execution counters required");
                        measurement.Ops = string.Join(",", Regex.Matches(xml, "PhysicalOp=\"([^\"]+)\"")
                            .Cast<Match>().Select(m => m.Groups[1].Value).Distinct());
                        while (reader.NextResult()) { while (reader.Read()) { } }
                    }
                }
                measurement.Reads = messages.SelectMany(message => Regex.Matches(message, @"scan count\s+\d+,\s*logical reads\s+(\d+)",
                    RegexOptions.IgnoreCase).Cast<Match>()).Sum(m => int.Parse(m.Groups[1].Value));
                Assert.That(measurement.Ops, Is.Not.Empty);
                return measurement;
            }
            finally
            {
                cn.InfoMessage -= handler;
                using (var clear = cn.CreateCommand())
                {
                    clear.CommandText = "SET STATISTICS XML OFF; SET STATISTICS IO OFF;";
                    clear.ExecuteNonQuery();
                }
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


        [Test]
        public void SubmitAuthorizationDefersOnlyTheExactTaskPostAndKeepsCsrfAfterTheActionPolicy()
        {
            var submit = SubmitDescriptor();
            var broad = typeof(ExamController).GetCustomAttributes(typeof(CustomAuthAttribute), false)
                .Cast<CustomAuthAttribute>().Single();
            Assert.That(broad.CanDeferToSubmitAction(submit, "POST"), Is.True);
            Assert.That(broad.CanDeferToSubmitAction(submit, "GET"), Is.False);
            Assert.That(broad.CanDeferToSubmitAction(submit, "HEAD"), Is.False);
            Assert.That(broad.CanDeferToSubmitAction(null, "POST"), Is.False);
            Assert.That(new CustomAuthAttribute(UserRole.Student, UserRole.Teacher)
                .CanDeferToSubmitAction(submit, "POST"), Is.False);
            Assert.That(new CustomAuthAttribute(UserRole.Student, UserRole.Admin)
                { DeferToSubmitAuthorization = true }.CanDeferToSubmitAction(submit, "POST"), Is.False);
            var save = new TaskAsyncActionDescriptor(typeof(ExamController).GetMethod(nameof(ExamController.SaveAnswer)),
                nameof(ExamController.SaveAnswer), new ReflectedAsyncControllerDescriptor(typeof(ExamController)));
            Assert.That(broad.CanDeferToSubmitAction(save, "POST"), Is.False);
            var alias = new TaskAsyncActionDescriptor(submit.TaskMethodInfo, "Alias",
                new ReflectedAsyncControllerDescriptor(typeof(ExamController)));
            Assert.That(broad.CanDeferToSubmitAction(alias, "POST"), Is.False);
            var other = new TaskAsyncActionDescriptor(typeof(OtherSubmitController).GetMethod(nameof(OtherSubmitController.SubmitExam)),
                nameof(OtherSubmitController.SubmitExam), new ReflectedAsyncControllerDescriptor(typeof(OtherSubmitController)));
            Assert.That(broad.CanDeferToSubmitAction(other, "POST"), Is.False);
            Assert.That(broad.CanDeferToSubmitAction(new AmbiguousSubmitDescriptor(submit), "POST"), Is.False);

            var previous = HttpContext.Current;
            try
            {
                var request = NewPost(null, null, true);
                HttpContext.Current = request;
                var context = new ControllerContext(new HttpContextWrapper(request), new RouteData(), new FixtureController());
                var selected = new ReflectedAsyncControllerDescriptor(typeof(ExamController))
                    .FindAction(context, nameof(ExamController.SubmitExam));
                Assert.That(selected, Is.TypeOf<TaskAsyncActionDescriptor>());
                Assert.That(broad.CanDeferToSubmitAction(selected, request.Request.HttpMethod), Is.True);
                var actual = FilterProviders.Providers.GetFilters(context, selected)
                    .Where(f => f.Instance is CustomAuthAttribute || f.Instance is ValidateAntiForgeryTokenAttribute).ToArray();
                Assert.That(actual.Length, Is.EqualTo(3));
                Assert.That(actual[0].Scope, Is.EqualTo(FilterScope.Controller));
                Assert.That(((CustomAuthAttribute)actual[0].Instance).DeferToSubmitAuthorization, Is.True);
                Assert.That(actual[1].Scope, Is.EqualTo(FilterScope.Action));
                Assert.That(((CustomAuthAttribute)actual[1].Instance).ConsolidatesSubmitAuthorization, Is.True);
                Assert.That(actual[2].Instance, Is.TypeOf<ValidateAntiForgeryTokenAttribute>());
            }
            finally { HttpContext.Current = previous; }
        }

        [Test]
        public async Task SubmitAuthorizationPipelineVerifiesOnceAndRejectsInvalidCsrfBeforeAction()
        {
            var sql = LocalSql();
            sql.InitialCatalog += "_SubmitAuth";
            new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient")
            }).Update();
            int studentId, teacherId;
            using (var db = OpenContext(sql.ConnectionString))
            {
                studentId = await db.Users.Where(u => u.Username == "hs_khoi6").Select(u => u.Id).SingleAsync();
                teacherId = await db.Users.Where(u => u.Username == "gv_tinhoc").Select(u => u.Id).SingleAsync();
            }
            var session = new TestSession();
            Func<int, UserSessionModel> reset = id =>
            {
                using (var db = OpenContext(sql.ConnectionString))
                {
                    var user = db.Users.Single(u => u.Id == id);
                    LoginDeviceGuardService.StartSession(user, DateTime.UtcNow.AddMinutes(-1));
                    db.SaveChanges();
                    var result = SessionFor(user);
                    result.LastVerifiedAt = DateTime.Now; // POST must still perform full verification.
                    return result;
                }
            };
            Func<ItExamDbContext> open = () => OpenContext(sql.ConnectionString);
            var counter = new CommandCounter();
            var previous = HttpContext.Current;
            try
            {
                session.Current = reset(studentId);
                // Real framework token generation/validation with a synthetic, in-process
                // HTTP context. No external requests or actual exam action execution.
                HttpContext.Current = NewPost(null, null, true);
                AntiForgery.GetTokens(null, out string cookie, out string token);
                Assert.That(cookie, Is.Not.Null.And.Not.Empty);
                Assert.That(token, Is.Not.Null.And.Not.Empty);

                DbInterception.Add(counter);
                try
                {
                    var positive = RunSubmitPipeline(session, open, cookie, token);
                    Assert.That(positive.ActionCalls, Is.EqualTo(1));
                    Assert.That(positive.DbContexts, Is.EqualTo(1));
                    Assert.That(positive.VerifiedStudentId, Is.EqualTo(studentId));
                    counter.Check("Submit MVC authorization (valid antiforgery)", 2, 1);

                    // Real MVC antiforgery validator rejects a missing or wrong token:
                    // the controller/action filter order still performs exactly one intended
                    // Touch, but the action-method sentinel is never reached.
                    foreach (var invalid in new[] { null, "invalid-form-token" })
                    {
                        var denied = RunSubmitPipeline(session, open, cookie, invalid);
                        Assert.That(denied.CsrfRejected, Is.True);
                        Assert.That(denied.ActionCalls, Is.Zero);
                        Assert.That(denied.DbContexts, Is.EqualTo(1));
                        counter.Check("Submit MVC authorization (invalid antiforgery)", 2, 1);
                    }
                    var noCookie = RunSubmitPipeline(session, open, null, token);
                    Assert.That(noCookie.CsrfRejected, Is.True);
                    Assert.That(noCookie.ActionCalls, Is.Zero);
                    counter.Check("Submit MVC authorization (missing antiforgery cookie)", 2, 1);

                    var saved = session.Current;
                    session.Current = null;
                    var anonymous = RunSubmitPipeline(session, open, null, null);
                    Assert.That(anonymous.Status, Is.EqualTo(401));
                    Assert.That(anonymous.ActionCalls, Is.Zero);
                    counter.Check("Submit anonymous", 0, 0);
                    var redirected = RunSubmitPipeline(session, open, null, null, ajax: false);
                    Assert.That(((RedirectToRouteResult)redirected.Result).RouteValues["action"], Is.EqualTo("Login"));
                    Assert.That(redirected.ActionCalls, Is.Zero);
                    counter.Check("Submit anonymous non-AJAX", 0, 0);

                    session.Current = saved;
                    session.Current.SecurityStamp = "stale-fixture-stamp";
                    var stale = RunSubmitPipeline(session, open, cookie, token);
                    Assert.That(stale.Status, Is.EqualTo(401));
                    Assert.That(stale.ActionCalls, Is.Zero);
                    counter.Check("Submit stale security stamp", 1, 0);
                }
                finally { DbInterception.Remove(counter); }

                session.Current = reset(teacherId);
                DbInterception.Add(counter);
                try
                {
                    var teacher = RunSubmitPipeline(session, open, null, null);
                    Assert.That(teacher.Status, Is.EqualTo(403));
                    Assert.That(teacher.ActionCalls, Is.Zero);
                    Assert.That(teacher.DbContexts, Is.EqualTo(1));
                    counter.Check("Submit wrong role", 2, 1);
                    var teacherRedirect = RunSubmitPipeline(session, open, null, null, ajax: false);
                    Assert.That(((RedirectToRouteResult)teacherRedirect.Result).RouteValues["action"], Is.EqualTo("AccessDenied"));
                    counter.Check("Submit wrong role non-AJAX", 2, 1);
                }
                finally { DbInterception.Remove(counter); }

                session.Current = reset(studentId);
                using (var db = OpenContext(sql.ConnectionString))
                {
                    var user = db.Users.Single(u => u.Id == studentId);
                    user.ActiveSessionLastActivityAt = DateTime.UtcNow.AddHours(-2);
                    db.SaveChanges();
                }
                DbInterception.Add(counter);
                try
                {
                    var expired = RunSubmitPipeline(session, open, cookie, token);
                    Assert.That(expired.Status, Is.EqualTo(401));
                    Assert.That(expired.ActionCalls, Is.Zero);
                    counter.Check("Submit expired device session", 3, 1);
                }
                finally { DbInterception.Remove(counter); }

                session.Current = reset(studentId);
                using (var db = OpenContext(sql.ConnectionString))
                {
                    var user = db.Users.Single(u => u.Id == studentId);
                    user.ActiveSessionStamp = null;
                    db.SaveChanges();
                }
                DbInterception.Add(counter);
                try
                {
                    var revoked = RunSubmitPipeline(session, open, cookie, token);
                    Assert.That(revoked.Status, Is.EqualTo(401));
                    Assert.That(revoked.ActionCalls, Is.Zero);
                    counter.Check("Submit revoked device session", 3, 1);
                }
                finally { DbInterception.Remove(counter); }

                session.Current = reset(studentId);
                using (var db = OpenContext(sql.ConnectionString))
                {
                    var user = db.Users.Single(u => u.Id == studentId);
                    user.ClassId = null;
                    db.SaveChanges();
                }
                DbInterception.Add(counter);
                try
                {
                    var incomplete = RunSubmitPipeline(session, open, cookie, token);
                    Assert.That(incomplete.Status, Is.EqualTo(403));
                    Assert.That(incomplete.ActionCalls, Is.Zero);
                    counter.Check("Submit incomplete profile", 2, 1);
                    var redirected = RunSubmitPipeline(session, open, cookie, token, ajax: false);
                    Assert.That(((RedirectToRouteResult)redirected.Result).RouteValues["action"], Is.EqualTo("CompleteProfile"));
                    Assert.That(redirected.ActionCalls, Is.Zero);
                    counter.Check("Submit incomplete profile non-AJAX", 2, 1);
                }
                finally { DbInterception.Remove(counter); }

                // The public workflow API still verifies independently if there was no
                // controller-authenticated request session. A stale session fails before grading.
                session.Current = reset(studentId);
                session.Current.SecurityStamp = "stale-direct-fixture";
                DbInterception.Add(counter);
                try
                {
                    using (var db = OpenContext(sql.ConnectionString))
                    {
                        var result = await Workflow(db, session).SubmitAndGradeExamAsync(new SubmitExamInputModel { AttemptId = 1 });
                        Assert.That(result.IsSuccess, Is.False);
                        Assert.That(result.VerifyStatus, Is.EqualTo(SessionVerifyStatus.SecurityStampMismatch));
                        counter.Check("Submit direct service fallback", 1, 0);
                    }
                }
                finally { DbInterception.Remove(counter); }
            }
            finally { HttpContext.Current = previous; }
        }

        private static TaskAsyncActionDescriptor SubmitDescriptor() =>
            new TaskAsyncActionDescriptor(typeof(ExamController).GetMethod(nameof(ExamController.SubmitExam),
                new[] { typeof(SubmitExamInputModel) }), nameof(ExamController.SubmitExam),
                new ReflectedAsyncControllerDescriptor(typeof(ExamController)));

        private sealed class AmbiguousSubmitDescriptor : TaskAsyncActionDescriptor
        {
            public AmbiguousSubmitDescriptor(TaskAsyncActionDescriptor descriptor)
                : base(descriptor.TaskMethodInfo, descriptor.ActionName, descriptor.ControllerDescriptor) { }
            public override object[] GetCustomAttributes(Type attributeType, bool inherit) =>
                attributeType == typeof(CustomAuthAttribute)
                    ? new object[] { new CustomAuthAttribute(UserRole.Student), new CustomAuthAttribute(UserRole.Student) }
                    : base.GetCustomAttributes(attributeType, inherit);
        }

        public sealed class OtherSubmitController : Controller
        {
            [HttpPost]
            [CustomAuth(UserRole.Student, VerifyWithDatabase = true, ConsolidatesSubmitAuthorization = true)]
            [ValidateAntiForgeryToken(Order = 1)]
            public Task<JsonResult> SubmitExam(SubmitExamInputModel input) => Task.FromResult<JsonResult>(null);
        }

        private sealed class FixtureController : Controller
        {
            public FixtureController() { ValidateRequest = false; }
        }

        private static HttpContext NewPost(string cookie, string token, bool ajax)
        {
            var context = new HttpContext(new SyntheticPostRequest(cookie, token, ajax));
            context.User = new GenericPrincipal(new GenericIdentity("fixture-student"), new string[0]);
            return context;
        }

        private sealed class SyntheticPostRequest : SimpleWorkerRequest
        {
            private readonly byte[] _body;
            private readonly string _cookie;
            private readonly bool _ajax;
            public SyntheticPostRequest(string cookie, string token, bool ajax)
                : base("/", AppDomain.CurrentDomain.BaseDirectory, "Exam/SubmitExam", "", new StringWriter())
            {
                _cookie = cookie;
                _ajax = ajax;
                _body = Encoding.UTF8.GetBytes(token == null ? "" :
                    "__RequestVerificationToken=" + HttpUtility.UrlEncode(token));
            }
            public override string GetHttpVerbName() => "POST";
            public override string GetKnownRequestHeader(int index)
            {
                if (index == HeaderContentType) return "application/x-www-form-urlencoded";
                if (index == HeaderContentLength) return _body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (index == HeaderCookie && _cookie != null) return AntiForgeryConfig.CookieName + "=" + _cookie;
                return base.GetKnownRequestHeader(index);
            }
            public override string GetUnknownRequestHeader(string name) =>
                _ajax && string.Equals(name, "X-Requested-With", StringComparison.OrdinalIgnoreCase)
                    ? "XMLHttpRequest" : base.GetUnknownRequestHeader(name);
            public override string[][] GetUnknownRequestHeaders() => _ajax
                ? new[] { new[] { "X-Requested-With", "XMLHttpRequest" } } : base.GetUnknownRequestHeaders();
            public override byte[] GetPreloadedEntityBody() => _body;
            public override int GetPreloadedEntityBodyLength() => _body.Length;
            public override int GetTotalEntityBodyLength() => _body.Length;
            public override bool IsEntireEntityBodyIsPreloaded() => true;
        }

        private static SubmitFixtureInvoker RunSubmitPipeline(TestSession session, Func<ItExamDbContext> open,
            string cookie, string token, bool ajax = true)
        {
            var previous = HttpContext.Current;
            try
            {
                var request = NewPost(cookie, token, ajax);
                HttpContext.Current = request;
                var context = new ControllerContext(new HttpContextWrapper(request), new RouteData(), new FixtureController());
                var invoker = new SubmitFixtureInvoker(session, open);
                try { Assert.That(invoker.InvokeAction(context, nameof(ExamController.SubmitExam)), Is.True); }
                catch (HttpAntiForgeryException) { invoker.CsrfRejected = true; }
                invoker.Status = request.Response.StatusCode;
                return invoker;
            }
            finally { HttpContext.Current = previous; }
        }

        // Real MVC invoker and reflected filter provider/order. Replace only the auth
        // filter's context factory with the private fixture DB; the action body is a sentinel.
        private sealed class SubmitFixtureInvoker : ControllerActionInvoker
        {
            private readonly TestSession _session;
            private readonly Func<ItExamDbContext> _open;
            public int ActionCalls, DbContexts, VerifiedStudentId, Status;
            public bool CsrfRejected;
            public ActionResult Result;

            public SubmitFixtureInvoker(TestSession session, Func<ItExamDbContext> open)
            { _session = session; _open = open; }

            protected override ActionDescriptor FindAction(ControllerContext controllerContext,
                ControllerDescriptor controllerDescriptor, string actionName) =>
                new ReflectedAsyncControllerDescriptor(typeof(ExamController)).FindAction(controllerContext, actionName);

            protected override FilterInfo GetFilters(ControllerContext controllerContext, ActionDescriptor actionDescriptor)
            {
                var info = base.GetFilters(controllerContext, actionDescriptor);
                for (int i = 0; i < info.AuthorizationFilters.Count; i++)
                    if (info.AuthorizationFilters[i] is CustomAuthAttribute auth)
                        info.AuthorizationFilters[i] = new FixtureAuthFilter(auth, _session, () => { DbContexts++; return _open(); });
                // Test the actual anti-forgery exception before production MVC error recovery.
                info.ExceptionFilters.Clear();
                return info;
            }

            protected override IDictionary<string, object> GetParameterValues(ControllerContext controllerContext,
                ActionDescriptor actionDescriptor) => new Dictionary<string, object>();

            protected override ActionResult InvokeActionMethod(ControllerContext controllerContext,
                ActionDescriptor actionDescriptor, IDictionary<string, object> parameters)
            {
                ActionCalls++;
                VerifiedStudentId = CustomAuthAttribute.GetVerifiedStudentSession(controllerContext.HttpContext)?.UserId ?? 0;
                return new EmptyResult();
            }

            protected override void InvokeActionResult(ControllerContext controllerContext, ActionResult actionResult)
            { Result = actionResult; }
        }

        private sealed class FixtureAuthFilter : IAuthorizationFilter
        {
            private readonly CustomAuthAttribute _auth;
            private readonly TestSession _session;
            private readonly Func<ItExamDbContext> _open;
            public FixtureAuthFilter(CustomAuthAttribute auth, TestSession session, Func<ItExamDbContext> open)
            { _auth = auth; _session = session; _open = open; }
            public void OnAuthorization(AuthorizationContext filterContext) =>
                _auth.AuthorizeRequest(filterContext, _session, _open);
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
            private readonly List<bool> _asyncFlags = new List<bool>();
            public bool ContainsCredentialColumns => _commands.Any(sql =>
                sql.IndexOf("PasswordHash", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sql.IndexOf("ActivationCodeHash", StringComparison.OrdinalIgnoreCase) >= 0);
            public int Count => _commands.Count;
            public int Writes => _commands.Count(sql => sql.IndexOf("UPDATE ", StringComparison.OrdinalIgnoreCase) >= 0);
            public bool AllAsyncFlagsAre(bool mode) => _asyncFlags.Count > 0 && _asyncFlags.All(flag => flag == mode);
            private void Record(DbCommand command, bool isAsync)
            { _commands.Add(command.CommandText); _asyncFlags.Add(isAsync); }
            public override void NonQueryExecuting(DbCommand command, DbCommandInterceptionContext<int> context) => Record(command, context.IsAsync);
            public override void ScalarExecuting(DbCommand command, DbCommandInterceptionContext<object> context) => Record(command, context.IsAsync);
            public override void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> context) => Record(command, context.IsAsync);

            public void Check(string operation, int total, int writes)
            {
                int actualWrites = _commands.Count(sql => sql.IndexOf("UPDATE ", StringComparison.OrdinalIgnoreCase) >= 0);
                TestContext.Progress.WriteLine($"{operation}: {_commands.Count} commands, {actualWrites} updates");
                Assert.That(_commands.Count, Is.EqualTo(total), operation);
                Assert.That(actualWrites, Is.EqualTo(writes), operation);
                _commands.Clear();
                _asyncFlags.Clear();
            }
        }
    }
}
