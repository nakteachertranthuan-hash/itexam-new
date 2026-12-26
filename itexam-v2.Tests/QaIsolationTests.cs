using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Mvc;
using System.Web.Routing;
using itexam_v2.Controllers;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Helpers.Session;
using itexam_v2.Migrations;
using itexam_v2.Models.Auth;
using itexam_v2.Models.Entities;
using itexam_v2.Services;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Email;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Practices;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    [NonParallelizable]
    public class QaIsolationTests
    {
        [TestCase(null, false)]
        [TestCase("false", false)]
        [TestCase("true", true)]
        [TestCase("TRUE", true)]
        [TestCase("", true)]
        [TestCase("typo", true)]
        public void ExplicitSettingFailsClosedAndAbsentPreservesProduction(string input, bool expected)
        {
            Assert.That(QaIsolation.Parse(input), Is.EqualTo(expected));
        }

        [TestCase("/qa-smoke")]
        [TestCase("/Account/Login")]
        [TestCase("/Home/Privacy")]
        public void AllowsOnlyExactAnonymousHttpsSmokeGets(string path)
        {
            Assert.That(QaIsolation.AllowsSmokeGet("GET", QaIsolation.Host, path, path, "/", true, false), Is.True);
            Assert.That(QaIsolation.AllowsSmokeGet("POST", QaIsolation.Host, path, path, "/", true, false), Is.False);
            Assert.That(QaIsolation.AllowsSmokeGet("HEAD", QaIsolation.Host, path, path, "/", true, false), Is.False);
            Assert.That(QaIsolation.AllowsSmokeGet("GET", QaIsolation.Host, path+"?x=1", path, "/", true, false), Is.False);
            Assert.That(QaIsolation.AllowsSmokeGet("GET", QaIsolation.Host, path, path, "/", false, false), Is.False);
            Assert.That(QaIsolation.AllowsSmokeGet("GET", QaIsolation.Host, path, path, "/", true, true), Is.False);
            Assert.That(QaIsolation.AllowsSmokeGet("GET", "apps.example.invalid", path, path, "/", true, false), Is.False);
            Assert.That(QaIsolation.AllowsSmokeGet("GET", QaIsolation.Host, path, path, "/child", true, false), Is.False);
        }

        [TestCase("/")]
        [TestCase("/Exam")]
        [TestCase("/Practice/Workspace")]
        [TestCase("/Account/GoogleLogin")]
        [TestCase("/SignalR")]
        [TestCase("/api")]
        [TestCase("/Account/Login/")]
        [TestCase("/account/login")]
        [TestCase("/%41ccount/Login")]
        public void DeniesEveryOtherPath(string path)
        {
            Assert.That(QaIsolation.AllowsSmokeGet("GET", QaIsolation.Host, path, path, "/", true, false), Is.False);
        }

        [Test]
        public async Task SmokeMvcActionsDoNotConstructDatabaseOrOfferLogin()
        {
            var previous = QaIsolation.ReadSetting;
            try
            {
                QaIsolation.ReadSetting = () => "true";
                using (var account = new AccountController())
                {
                    var result = (ViewResult)await account.Login((string)null);
                    Assert.That(result.ViewName, Is.EqualTo("QaLoginSmoke"));
                    Assert.That(result.Model, Is.Null);
                }
                using (var home = new HomeController())
                {
                    Assert.That(home.Privacy(), Is.TypeOf<ViewResult>());
                    Assert.That((bool)home.ViewData["QaSmoke"], Is.True);
                }
            }
            finally { QaIsolation.ReadSetting = previous; }
        }

        [Test]
        public async Task ModeBlocksWorkerAndExternalBoundariesBeforeDatabaseOrCredentialAccess()
        {
            var previous = QaIsolation.ReadSetting;
            try
            {
                QaIsolation.ReadSetting = () => "true";
                PracticeDriveQueueWorker.Start();
                PracticeDriveQueueWorker.Wake();
                ExamPracticeCaptureWorker.Start();
                ExamPracticeCaptureWorker.Wake();
                await PracticeDriveQueue.SweepExpiredPracticesAsync(CancellationToken.None);
                await ExamPracticeCaptureOutbox.SweepAsync(CancellationToken.None);
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(null, null, CancellationToken.None), Is.False);
                Assert.That(await ExamPracticeCaptureWorker.ProcessNextAsync(null, CancellationToken.None), Is.False);
                Assert.That(await PracticeDriveQueue.ExpirePracticeAsync(1), Is.False);
                Assert.ThrowsAsync<InvalidOperationException>(() => PracticeDriveQueue.EnqueueAsync(null, PracticeDriveJobKind.CreatePracticeFile, 1));
                Assert.ThrowsAsync<InvalidOperationException>(() => ExamPracticeCaptureOutbox.EnqueueAsync(null,
                    new ExamPracticeArtifact { CloudFileId = "existing-fake-ref" }, null, DateTime.Now, true));
                Assert.Throws<InvalidOperationException>(() => new GoogleDriveStorageProvider());
                Assert.Throws<InvalidOperationException>(() => { var ignored = R2UploadService.Instance; });
                int tokens = 0;
                using (var http = new HttpClient(new NoNetworkHandler()))
                {
                    var mail = new GoogleWorkspaceEmailService(http, ct => { tokens++; return Task.FromResult("fake"); }, "qa@example.invalid", "QA");
                    Assert.ThrowsAsync<InvalidOperationException>(() => mail.SendHtmlEmailAsync("student@example.invalid", "QA", "test"));
                    Assert.That(tokens, Is.Zero);
                }
                var google = await new GoogleAuthProvider().VerifyTokenOrInputAsync(null);
                Assert.That(google.IsSuccess, Is.False);
                Assert.That(google.Message, Is.EqualTo(QaIsolation.BlockedMessage));
            }
            finally { QaIsolation.ReadSetting = previous; }
        }

        [Test]
        public void FunctionalSettingsCannotAccidentallyEnableOrdinaryProductionOrAnonymousSmoke()
        {
            using (var scope = new FunctionalConfigScope())
            {
                Assert.That(QaIsolation.Enabled, Is.True);
                Assert.That(QaIsolation.FunctionalEnabled, Is.True);
                foreach (string isolation in new[] { null, "false", "", "typo" })
                {
                    QaIsolation.ReadSetting = () => isolation;
                    Assert.That(QaIsolation.Enabled, Is.True);
                    Assert.That(QaIsolation.FunctionalRequested, Is.True);
                    Assert.That(QaIsolation.FunctionalEnabled, Is.False);
                }

                scope.Settings.Clear();
                QaIsolation.ReadSetting = () => null;
                Assert.That(QaIsolation.Enabled, Is.False);
                Assert.That(QaIsolation.FunctionalRequested, Is.False);
                QaIsolation.ReadSetting = () => "true";
                Assert.That(QaIsolation.Enabled, Is.True);
                Assert.That(QaIsolation.FunctionalRequested, Is.False);
                Assert.That(QaIsolation.AllowsSmokeGet("GET", QaIsolation.Host, "/qa-smoke", "/qa-smoke", "/", true, false), Is.True);
            }
        }

        [Test]
        public void FunctionalGateRequiresExactPathsMethodsHeaderHostAndDirectHttps()
        {
            using (var scope = new FunctionalConfigScope())
            {
                string[] key = { scope.Header };
                Assert.That(QaIsolation.AllowsFunctionalRequest("GET", scope.Target.Host.ToUpperInvariant(), scope.Target.Host,
                    QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, "/", true, 443, false, key), Is.True);
                Assert.That(QaIsolation.AllowsFunctionalRequest("POST", scope.Target.Host, scope.Target.Host,
                    QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, "/", true, 443, false, key), Is.True);
                Assert.That(QaIsolation.AllowsFunctionalRequest("GET", scope.Target.Host, scope.Target.Host,
                    QaIsolation.FunctionalProofPath, QaIsolation.FunctionalProofPath, QaIsolation.FunctionalProofPath, "/", true, 443, false, key), Is.True);
                Assert.That(QaIsolation.AllowsFunctionalRequest("POST", scope.Target.Host, scope.Target.Host,
                    QaIsolation.FunctionalLogoutPath, QaIsolation.FunctionalLogoutPath, QaIsolation.FunctionalLogoutPath, "/", true, 443, false, key), Is.True);

                foreach (string route in new[] { "/", "/qa-smoke", "/Account/Login/", "/account/login",
                    "/%41ccount/Login", "/Account/Login?x=1", "/Account/Login%3fx=1", "/Account//Login",
                    "/Account/GoogleLogin", "/Account/ForgotPassword", "/Account/ResetPassword", "/Account/LoginTransfer",
                    "/Account/UploadAvatar", "/Exam", "/Practice/Workspace", "/signalr", "/api",
                    "/Content/site.css", "/App_Data/config.xml", "/bin/itexam-v2.dll" })
                    Assert.That(QaIsolation.AllowsFunctionalRequest("GET", scope.Target.Host, scope.Target.Host,
                        route, route, route, "/", true, 443, false, key), Is.False, route);

                Assert.That(QaIsolation.AllowsFunctionalRequest("HEAD", scope.Target.Host, scope.Target.Host,
                    QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, "/", true, 443, false, key), Is.False);
                Assert.That(QaIsolation.AllowsFunctionalRequest("POST", scope.Target.Host, scope.Target.Host,
                    QaIsolation.FunctionalProofPath, QaIsolation.FunctionalProofPath, QaIsolation.FunctionalProofPath, "/", true, 443, false, key), Is.False);
                Assert.That(QaIsolation.AllowsFunctionalRequest("GET", scope.Target.Host, scope.Target.Host,
                    QaIsolation.FunctionalLogoutPath, QaIsolation.FunctionalLogoutPath, QaIsolation.FunctionalLogoutPath, "/", true, 443, false, key), Is.False);
                foreach (string host in new[] { "example.invalid", "www." + scope.Target.Host, scope.Target.Host + ":443",
                    scope.Target.Host + ".", scope.Target.Host + ",example.invalid" })
                    Assert.That(QaIsolation.AllowsFunctionalRequest("GET", scope.Target.Host, host,
                        QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, "/", true, 443, false, key), Is.False);
                Assert.That(QaIsolation.AllowsFunctionalRequest("GET", "example.invalid", scope.Target.Host,
                    QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, "/", true, 443, false, key), Is.False);
                Assert.That(QaIsolation.AllowsFunctionalRequest("GET", scope.Target.Host, scope.Target.Host,
                    QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, "/child", true, 443, false, key), Is.False);
                Assert.That(QaIsolation.AllowsFunctionalRequest("GET", scope.Target.Host, scope.Target.Host,
                    QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, "/", false, 443, false, key), Is.False);
                Assert.That(QaIsolation.AllowsFunctionalRequest("POST", scope.Target.Host, scope.Target.Host,
                    QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, "/", true, 443, true, key), Is.False);
                Assert.That(QaIsolation.AllowsFunctionalRequest("GET", scope.Target.Host, scope.Target.Host,
                    QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, "/", true, 8443, false, key), Is.False);

                foreach (var bad in new[] { null, Array.Empty<string>(), new[] { "" }, new[] { scope.Header + "=" },
                    new[] { scope.Header, scope.Header }, new[] { scope.Header + "," + scope.Header }, new[] { new string('A', 43) } })
                    Assert.That(QaIsolation.AllowsFunctionalRequest("GET", scope.Target.Host, scope.Target.Host,
                        QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, QaIsolation.FunctionalLoginPath, "/", true, 443, false, bad), Is.False);
            }
        }

        [Test]
        public void FunctionalGateRequiresExactNativeOriginalTargetAndDoesNotDecodeOrTrim()
        {
            using (var scope = new FunctionalConfigScope())
            {
                var canonical = QaIsolation.FunctionalLoginPath;
                bool Admits(string native, string[] key) => QaIsolation.AllowsFunctionalRequest(
                    "GET", scope.Target.Host, scope.Target.Host, canonical, canonical, native,
                    "/", true, 443, false, key);
                var valid = new[] { scope.Header };
                var wrong = new[] { new string('A', 43) };
                Assert.That(Admits(canonical, valid), Is.True);
                Assert.That(Admits(canonical, wrong), Is.False);
                Assert.That(Admits(canonical, null), Is.False);
                foreach (string native in new[] { null, "", " ", canonical + " ", canonical + "," + canonical,
                    "/Account/%4cogin", "/Account/%4Cogin", "/%41ccount/Login", "/Account%2fLogin",
                    "/Account/%254cogin", "/Account//Login", "/Account/./Login", "/x/../Account/Login",
                    "/Account/Login/", "/Account/Login?", "/Account/Login?x=1", "/Account%5cLogin",
                    "https://qa.example.invalid/Account/Login" })
                {
                    // RawUrl and Path have both already normalized to the canonical route.
                    // The independently preserved wire target must still deny with every key state.
                    Assert.That(Admits(native, valid), Is.False);
                    Assert.That(Admits(native, wrong), Is.False);
                    Assert.That(Admits(native, null), Is.False);
                }
            }
        }

        [Test]
        public void UnavailableNativeOriginalTargetFailsClosedWithoutHeaderFallback()
        {
            Assert.That(QaIsolation.ReadIisOriginalTarget(null), Is.Null);
            Assert.That(QaIsolation.ReadIisOriginalTarget(() => null), Is.Null);
            Assert.That(QaIsolation.ReadIisOriginalTarget(() => throw new System.Web.HttpException()), Is.Null);
            Assert.That(QaIsolation.ReadIisOriginalTarget(() => throw new System.Security.SecurityException()), Is.Null);
            Assert.That(QaIsolation.ReadIisOriginalTarget(() => throw new InvalidOperationException()), Is.Null);
            Assert.That(QaIsolation.ReadIisOriginalTarget(() => " /Account/Login "), Is.EqualTo(" /Account/Login "));
        }

        [Test]
        public void FunctionalGateExpiresAndRejectsMalformedOrIncompleteConfiguration()
        {
            using (var scope = new FunctionalConfigScope())
            {
                Assert.That(QaIsolation.FunctionalEnabled, Is.True);
                QaIsolation.ReadUtcNow = () => scope.Now.AddMinutes(4);
                Assert.That(QaIsolation.FunctionalEnabled, Is.False);
                QaIsolation.ReadUtcNow = () => scope.Now;
                scope.Settings[QaIsolation.FunctionalIssuedSetting] = scope.Utc(scope.Now.AddSeconds(1));
                Assert.That(QaIsolation.FunctionalEnabled, Is.False);
                scope.Settings[QaIsolation.FunctionalIssuedSetting] = scope.Utc(scope.Now.AddSeconds(-1));
                scope.Settings[QaIsolation.FunctionalExpiresSetting] = scope.Utc(scope.Now.AddMinutes(6));
                Assert.That(QaIsolation.FunctionalEnabled, Is.False);
                scope.Settings[QaIsolation.FunctionalExpiresSetting] = "wrong";
                Assert.That(QaIsolation.FunctionalEnabled, Is.False);
                scope.Settings[QaIsolation.FunctionalExpiresSetting] = scope.Utc(scope.Now.AddSeconds(90));
                Assert.That(QaIsolation.FunctionalEnabled, Is.True);
                QaIsolation.ReadQaConnectionValid = _ => false;
                Assert.That(QaIsolation.FunctionalEnabled, Is.False);
                QaIsolation.ReadQaConnectionValid = _ => true;
                QaIsolation.ReadPhysicalRootValid = _ => true;
                QaIsolation.ReadTarget = () => null;
                Assert.That(QaIsolation.FunctionalEnabled, Is.False);
                QaIsolation.ReadTarget = () => scope.Target;
                scope.Settings.Remove(QaIsolation.FunctionalDigestSetting);
                Assert.That(QaIsolation.FunctionalEnabled, Is.False);
                Assert.That(QaIsolation.Enabled, Is.True);
            }
        }

        [Test]
        public void FunctionalFormRejectsUnexpectedDuplicateOverrideAndLargeBodies()
        {
            string[] login = { "__RequestVerificationToken", "UsernameOrEmail", "Password", "ReturnUrl" };
            string[] logout = { "__RequestVerificationToken" };
            const string form = "application/x-www-form-urlencoded";
            Assert.That(QaIsolation.AllowsFunctionalPostForm(QaIsolation.FunctionalLoginPath, form, 400, login, k => 1), Is.True);
            Assert.That(QaIsolation.AllowsFunctionalPostForm(QaIsolation.FunctionalLogoutPath, form + "; charset=utf-8", 200, logout, k => 1), Is.True);
            Assert.That(QaIsolation.AllowsFunctionalPostForm(QaIsolation.FunctionalLoginPath, form, 400, login.Concat(new[] { "X-HTTP-Method-Override" }).ToArray(), k => 1), Is.False);
            Assert.That(QaIsolation.AllowsFunctionalPostForm(QaIsolation.FunctionalLogoutPath, form, 200, logout.Concat(new[] { "_method" }).ToArray(), k => 1), Is.False);
            Assert.That(QaIsolation.AllowsFunctionalPostForm(QaIsolation.FunctionalLoginPath, form, 400, login,
                k => k == "Password" ? 2 : 1), Is.False);
            Assert.That(QaIsolation.AllowsFunctionalPostForm(QaIsolation.FunctionalLoginPath, form, 9000, login, k => 1), Is.False);
            Assert.That(QaIsolation.AllowsFunctionalPostForm(QaIsolation.FunctionalLoginPath, "multipart/form-data", 400, login, k => 1), Is.False);
            foreach (var bad in new[] { ";charset=latin1", ";charset=utf-8;charset=utf-8", ", application/x-www-form-urlencoded", ";junk" })
                Assert.That(QaIsolation.AllowsFunctionalPostForm(QaIsolation.FunctionalLoginPath, form + bad, 400, login, k => 1), Is.False);
        }

        [Test]
        public void FunctionalTicketRequiresExactUnexpiredSyntheticIdentity()
        {
            using (var scope = new FunctionalConfigScope())
            {
                var active = new System.Web.Security.FormsIdentity(new System.Web.Security.FormsAuthenticationTicket(1, scope.Username, DateTime.Now.AddMinutes(-1), DateTime.Now.AddMinutes(1), false, ""));
                var expired = new System.Web.Security.FormsIdentity(new System.Web.Security.FormsAuthenticationTicket(1, scope.Username, DateTime.Now.AddMinutes(-2), DateTime.Now.AddMinutes(-1), false, ""));
                Assert.That(QaIsolation.HasExactFunctionalTicket(active, scope.Username), Is.True);
                Assert.That(QaIsolation.HasExactFunctionalTicket(expired, scope.Username), Is.False);
                Assert.That(QaIsolation.HasExactFunctionalTicket(null, scope.Username), Is.False);
                Assert.That(QaIsolation.HasExactFunctionalTicket(active, scope.Username.ToUpperInvariant()), Is.False);
            }
        }

        [Test]
        public void PrivateTargetPresenceFailsClosedOnAmbiguousAccess()
        {
            const string root = @"C:\isolated\fixture\testsite";
            Assert.That(QaIsolation.PrivateTargetFileExists(root, p => System.IO.FileAttributes.Normal), Is.True);
            Assert.That(QaIsolation.PrivateTargetFileExists(root, p => throw new System.IO.FileNotFoundException()), Is.False);
            Assert.That(QaIsolation.PrivateTargetFileExists(root, p => throw new System.IO.DirectoryNotFoundException()), Is.False);
            Assert.That(QaIsolation.PrivateTargetFileExists(root, p => throw new UnauthorizedAccessException()), Is.True);
        }

        [Test]
        public void FunctionalPhysicalRootRejectsOldAliasesAndReparsePoints()
        {
            const string valid = @"C:\isolated\fixture\testsite";
            Assert.That(QaIsolation.IsQaPhysicalRoot(valid, p => System.IO.FileAttributes.Directory), Is.True);
            foreach (var bad in new[] { @"C:\", @"C:\isolated\fixture\..\fixture\testsite", @"\\server\fixture\testsite" })
                Assert.That(QaIsolation.IsQaPhysicalRoot(bad, p => System.IO.FileAttributes.Directory), Is.False);
            Assert.That(QaIsolation.IsQaPhysicalRoot(valid, p => System.IO.FileAttributes.Directory | System.IO.FileAttributes.ReparsePoint), Is.False);
            using (var scope = new FunctionalConfigScope())
            {
                QaIsolation.ReadPhysicalRootValid = _ => false;
                Assert.That(QaIsolation.FunctionalEnabled, Is.False);
                QaIsolation.ReadPhysicalRootValid = _ => true;
                foreach (var id in new[] { "0", "-1", "01", "2147483648", "" })
                {
                    scope.Settings[QaIsolation.FunctionalUserIdSetting] = id;
                    Assert.That(QaIsolation.FunctionalEnabled, Is.False);
                }
            }
        }

        [Test]
        public void FunctionalConfigRestrictsExactQaSqlConnectionAndSyntheticStudent()
        {
            const string cs = "Data Source=sql.example.invalid;Initial Catalog=DisposableQaFixture;User ID=fixture_login;Password=test-not-a-secret;MultipleActiveResultSets=True;TrustServerCertificate=True;Persist Security Info=False";
            var target = NewDummyTarget();
            Assert.That(QaIsolation.IsExactQaConnection(cs, "System.Data.SqlClient", target), Is.True);
            Assert.That(QaIsolation.IsExactQaConnection(cs.Replace("DisposableQaFixture", "other_db"), "System.Data.SqlClient", target), Is.False);
            Assert.That(QaIsolation.IsExactQaConnection(cs.Replace("fixture_login", "other_user"), "System.Data.SqlClient", target), Is.False);
            Assert.That(QaIsolation.IsExactQaConnection(cs.Replace("sql.example.invalid", "127.0.0.1"), "System.Data.SqlClient", target), Is.False);
            Assert.That(QaIsolation.IsExactQaConnection(cs + ";Integrated Security=True", "System.Data.SqlClient", target), Is.False);
            Assert.That(QaIsolation.IsExactQaConnection(cs + ";Failover Partner=other", "System.Data.SqlClient", target), Is.False);
            Assert.That(QaIsolation.IsExactQaConnection(cs, "OtherProvider", target), Is.False);
            using (var scope = new FunctionalConfigScope())
            {
                Assert.That(QaIsolation.IsConfiguredSyntheticStudent(123, scope.Username, scope.Username + "@example.invalid", UserRole.Student), Is.True);
                Assert.That(QaIsolation.IsConfiguredSyntheticStudent(123, scope.Username, scope.Username + "@example.invalid", UserRole.Teacher), Is.False);
                Assert.That(QaIsolation.IsConfiguredSyntheticStudent(123, scope.Username, "unrelated@example.invalid", UserRole.Student), Is.False);
                Assert.That(QaIsolation.IsConfiguredSyntheticStudent(124, scope.Username, scope.Username + "@example.invalid", UserRole.Student), Is.False);
                Assert.That(QaIsolation.IsConfiguredSyntheticUsername("hs_khoi6"), Is.False);
                Assert.That(QaIsolation.IsConfiguredSyntheticUsername(scope.Username.ToUpperInvariant()), Is.False);
            }
        }

        [Test]
        public void FunctionalControllerDoesNotInitializeEmailGoogleOrDriveAndRejectsDirectUnadmittedRoutes()
        {
            using (new FunctionalConfigScope())
            using (var account = new AccountController())
            {
                object Field(string name) => typeof(AccountController).GetField(name,
                    BindingFlags.Instance | BindingFlags.NonPublic).GetValue(account);
                Assert.That(Field("_db"), Is.Not.Null);
                Assert.That(Field("_accountService"), Is.Not.Null);
                Assert.That(Field("_emailSender"), Is.Null);
                Assert.That(Field("_passwordResetService"), Is.Null);
                Assert.That(Field("_profileService"), Is.Null);
                Assert.That(new AuthProviderFactory().GetProvider(AuthProviderType.Local), Is.TypeOf<LocalAuthProvider>());
                Assert.Throws<NotSupportedException>(() => new AuthProviderFactory().GetProvider(AuthProviderType.Google));
                Assert.Throws<InvalidOperationException>(() => new GoogleDriveStorageProvider());
                Assert.Throws<InvalidOperationException>(() => { var ignored = R2UploadService.Instance; });
                Assert.That(account.Login((string)null).GetAwaiter().GetResult(), Is.TypeOf<HttpStatusCodeResult>());
                Assert.That(account.QaSessionProof().GetAwaiter().GetResult(), Is.TypeOf<HttpNotFoundResult>());
            }
        }

        [Test]
        public void FunctionalPostIdentityAdmitsOnlyAnonymousLoginAndExactSyntheticLogoutTicket()
        {
            using (var scope = new FunctionalConfigScope())
            {
                var anonymous = new System.Security.Principal.GenericIdentity("");
                var other = new System.Security.Principal.GenericIdentity("unrelated-fixture");
                var exact = new System.Web.Security.FormsIdentity(new System.Web.Security.FormsAuthenticationTicket(
                    1, scope.Username, DateTime.Now.AddMinutes(-1), DateTime.Now.AddMinutes(1), false, ""));
                var wrong = new System.Web.Security.FormsIdentity(new System.Web.Security.FormsAuthenticationTicket(
                    1, "wrong-fixture", DateTime.Now.AddMinutes(-1), DateTime.Now.AddMinutes(1), false, ""));
                var expired = new System.Web.Security.FormsIdentity(new System.Web.Security.FormsAuthenticationTicket(
                    1, scope.Username, DateTime.Now.AddMinutes(-2), DateTime.Now.AddMinutes(-1), false, ""));
                bool Login(System.Security.Principal.IIdentity identity) =>
                    FunctionalQaPostGate.AllowsIdentity(true, false, identity?.IsAuthenticated == true, false);
                bool Logout(System.Security.Principal.IIdentity identity) =>
                    FunctionalQaPostGate.AllowsIdentity(false, true, identity?.IsAuthenticated == true,
                        QaIsolation.HasExactFunctionalTicket(identity as System.Web.Security.FormsIdentity, identity?.Name));
                Assert.That(Login(null), Is.True);
                Assert.That(Login(anonymous), Is.True);
                Assert.That(Login(exact), Is.False);
                Assert.That(Login(other), Is.False);
                Assert.That(Logout(exact), Is.True);
                Assert.That(Logout(null), Is.False);
                Assert.That(Logout(anonymous), Is.False);
                Assert.That(Logout(other), Is.False);
                Assert.That(Logout(wrong), Is.False);
                Assert.That(Logout(expired), Is.False);
                Assert.That(FunctionalQaPostGate.AllowsIdentity(false, false, true, true), Is.False);
                Assert.That(FunctionalQaPostGate.AllowsIdentity(true, true, true, true), Is.False);
                Assert.That(FunctionalQaPostGate.AllowsIdentity(false, true, false, true), Is.False);
            }
        }

        [TestCase("missing-cookie")]
        [TestCase("missing-form-token")]
        [TestCase("wrong-cookie")]
        [TestCase("wrong-form-token")]
        public void FunctionalPostPrevalidationMapsFrameworkTokenRejectionsToBadRequest(string syntheticReason)
        {
            // The framework's token validation throws HttpAntiForgeryException for these
            // failure conditions. Exercise the mapping without handling or generating secrets.
            int calls = 0;
            int status = FunctionalQaPostGate.ValidationStatus(() =>
            {
                calls++;
                throw new HttpAntiForgeryException(syntheticReason);
            });
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(status, Is.EqualTo(400));
        }

        [Test]
        public void FunctionalPostPrevalidationAdmitsSuccessfulValidationAndFailsClosedOnUnexpectedErrors()
        {
            int calls = 0;
            Assert.That(FunctionalQaPostGate.ValidationStatus(() => { calls++; }), Is.Zero);
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(FunctionalQaPostGate.ValidationStatus(() => throw new InvalidOperationException("synthetic")), Is.EqualTo(503));
            Assert.That(FunctionalQaPostGate.ValidationStatus(null), Is.EqualTo(503));
        }

        [Test]
        public void FunctionalExpiredFormReturnsDirectGenericBadRequestWithoutRequestOrSessionAccess()
        {
            using (var scope = new FunctionalConfigScope())
            {
                Assert.That(QaIsolation.FunctionalEnabled, Is.True);
                AssertFunctionalCsrfDenied();
                // A request can reach this filter just after its authorization window expires.
                QaIsolation.ReadUtcNow = () => scope.Now.AddMinutes(4);
                Assert.That(QaIsolation.FunctionalEnabled, Is.False);
                Assert.That(QaIsolation.FunctionalRequested, Is.True);
                AssertFunctionalCsrfDenied();
                var other = NewCsrfContext(true, new InvalidOperationException("synthetic"));
                new ExpiredFormFilter().OnException(other);
                Assert.That(other.ExceptionHandled, Is.False, "Unrelated exceptions are not swallowed.");
            }
        }

        [TestCase((string)null)]
        [TestCase("true")]
        public void OrdinaryAndSmokeExpiredFormRecoveryRemainUnchanged(string isolation)
        {
            using (var scope = new FunctionalConfigScope())
            {
                scope.Settings.Clear();
                QaIsolation.ReadSetting = () => isolation;
                Assert.That(QaIsolation.FunctionalRequested, Is.False);
                var context = NewCsrfContext(false, new HttpAntiForgeryException("synthetic invalid token"));
                new ExpiredFormFilter().OnException(context);
                Assert.That(context.ExceptionHandled, Is.True);
                Assert.That(context.Result, Is.TypeOf<RedirectToRouteResult>());
                Assert.That(((RedirectToRouteResult)context.Result).RouteValues["action"], Is.EqualTo("Login"));
                Assert.That(context.Controller.TempData[ExpiredFormFilter.NoticeKey], Is.EqualTo(ExpiredFormFilter.Notice));
            }
        }

        private static void AssertFunctionalCsrfDenied()
        {
            var context = NewCsrfContext(true, new HttpAntiForgeryException("synthetic invalid token"));
            new ExpiredFormFilter().OnException(context);
            Assert.That(context.ExceptionHandled, Is.True);
            Assert.That(context.Result, Is.TypeOf<HttpStatusCodeResult>());
            Assert.That(((HttpStatusCodeResult)context.Result).StatusCode, Is.EqualTo(400));
            Assert.That(context.HttpContext.Response.StatusCode, Is.EqualTo(400));
            Assert.That(context.HttpContext.Response.TrySkipIisCustomErrors, Is.True);
            Assert.That(context.HttpContext.Response.SuppressFormsAuthenticationRedirect, Is.True);
            Assert.That(context.Controller.TempData.Count, Is.EqualTo(1));
            Assert.That(context.Controller.TempData["unchanged"], Is.EqualTo("sentinel"));
            Assert.That(context.Controller.TempData.ContainsKey(ExpiredFormFilter.NoticeKey), Is.False);
        }

        private static ExceptionContext NewCsrfContext(bool forbidRequest, Exception exception)
        {
            var controller = new FilterFixtureController
            {
                TempData = new TempDataDictionary { ["unchanged"] = "sentinel" }
            };
            var route = new RouteData();
            route.Values["controller"] = "Account";
            route.Values["action"] = "Login";
            return new ExceptionContext(new ControllerContext(new FilterFixtureHttpContext(forbidRequest), route, controller), exception);
        }

        private sealed class FilterFixtureController : Controller { }
        private sealed class FilterFixtureHttpContext : HttpContextBase
        {
            private readonly bool _forbidRequest;
            private readonly FilterFixtureRequest _request = new FilterFixtureRequest();
            private readonly FilterFixtureResponse _response = new FilterFixtureResponse();
            public FilterFixtureHttpContext(bool forbidRequest) { _forbidRequest = forbidRequest; }
            public override HttpRequestBase Request => _forbidRequest
                ? throw new AssertionException("Functional CSRF rejection must not inspect the request.") : (HttpRequestBase)_request;
            public override HttpResponseBase Response => _response;
            public override HttpSessionStateBase Session => throw new AssertionException("CSRF filter must not access session.");
        }
        private sealed class FilterFixtureResponse : HttpResponseBase
        {
            public override int StatusCode { get; set; } = 200;
            public override bool TrySkipIisCustomErrors { get; set; }
            public override bool SuppressFormsAuthenticationRedirect { get; set; }
        }
        private sealed class FilterFixtureRequest : HttpRequestBase
        {
            private readonly NameValueCollection _headers = new NameValueCollection();
            public override NameValueCollection Headers => _headers;
            public override string[] AcceptTypes => Array.Empty<string>();
            public override string ContentType => "application/x-www-form-urlencoded";
            public override Uri Url => new Uri("https://qa.example.invalid/Account/Login");
            public override UnvalidatedRequestValuesBase Unvalidated => new FilterFixtureForm();
        }
        private sealed class FilterFixtureForm : UnvalidatedRequestValuesBase
        {
            public override NameValueCollection Form => new NameValueCollection { ["ReturnUrl"] = "/Account/QaSessionProof" };
            public override NameValueCollection QueryString => new NameValueCollection();
        }

        [Test]
        public async Task FunctionalAuthUsesRealLocalSqlOnlyForFreshSyntheticStudentAndDoesNotCreateTransfers()
        {
            // Never connect to hosting. CI's LocalDB and a distinct disposable catalog only.
            var configured = Environment.GetEnvironmentVariable("ITEXAM_PRESENCE_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured))
                Assert.Ignore("Set ITEXAM_PRESENCE_TEST_SQL for the private CI LocalDB.");
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(string.Equals(sql.DataSource, @"(localdb)\ITExam_CI", StringComparison.OrdinalIgnoreCase)
                && sql.IntegratedSecurity, Is.True, "Functional QA integration fixture must be private LocalDB.");
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_Presence_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);
            sql.InitialCatalog += "_FunctionalAuth";
            new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient")
            }).Update();

            string username = "qa_auth_" + Guid.NewGuid().ToString("N");
            string password = Guid.NewGuid().ToString("N");
            int fixtureId;
            var target = NewDummyTarget();
            var now = new DateTime(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
            var expires = now.AddMinutes(3);
            using (var db = OpenFunctionalFixture(sql.ConnectionString))
            {
                var fixture = db.Users.Add(new AppUser
                {
                    Username = username, FullName = "QA synthetic fixture", Email = username + "@example.invalid",
                    Role = UserRole.Student, PasswordHash = PasswordHasherHelper.HashPassword(password)
                });
                await db.SaveChangesAsync();
                fixtureId = fixture.Id;
                target.DataSource = sql.DataSource;
                target.Catalog = sql.InitialCatalog;
                target.DatabaseUser = await db.Database.SqlQuery<string>("SELECT USER_NAME()").SingleAsync();
                target.Login = await db.Database.SqlQuery<string>("SELECT SUSER_SNAME()").SingleAsync();
                target.OriginalLogin = await db.Database.SqlQuery<string>("SELECT ORIGINAL_LOGIN()").SingleAsync();
                target.ServerName = await db.Database.SqlQuery<string>("SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName'))").SingleAsync();
                await db.Database.ExecuteSqlCommandAsync(@"CREATE TABLE dbo.QaFunctionalRunMarker (
                    RunId uniqueidentifier NOT NULL PRIMARY KEY, RunNonceSha256 char(64) NOT NULL,
                    FixtureUserId int NOT NULL, FixtureUsername nvarchar(80) NOT NULL, ExpiresUtc datetime2(0) NOT NULL,
                    EnvironmentName nvarchar(32) NOT NULL, TargetHost nvarchar(253) NOT NULL, TargetPhysicalRoot nvarchar(1024) NOT NULL)");
                using (new FunctionalConfigScope(username, fixtureId, target, now))
                    Assert.That(QaIsolation.VerifyDatabaseMarker(db.Database.Connection, null), Is.False, "Missing marker fails closed.");
                await db.Database.ExecuteSqlCommandAsync(@"INSERT INTO dbo.QaFunctionalRunMarker
                    (RunId, RunNonceSha256, FixtureUserId, FixtureUsername, ExpiresUtc, EnvironmentName, TargetHost, TargetPhysicalRoot)
                    VALUES (@p0,@p1,@p2,@p3,@p4,'isolated-qa',@p5,@p6)",
                    target.RunId, target.NonceSha256, fixtureId, username, expires, target.Host, target.PhysicalRoot);
            }
            var session = new TestFunctionalSession();
            using (new FunctionalConfigScope(username, fixtureId, target, now))
            using (var db = OpenFunctionalFixture(sql.ConnectionString))
            {
                Assert.That(QaIsolation.VerifyDatabaseMarker(db.Database.Connection, null), Is.True);
                string goodNonce = target.NonceSha256;
                target.NonceSha256 = new string('d', 64);
                Assert.That(QaIsolation.VerifyDatabaseMarker(db.Database.Connection, null), Is.False, "Wrong marker nonce.");
                target.NonceSha256 = goodNonce;
                string goodUser = target.DatabaseUser;
                target.DatabaseUser = "wrong_fixture_user";
                Assert.That(QaIsolation.VerifyDatabaseMarker(db.Database.Connection, null), Is.False, "Wrong database identity.");
                target.DatabaseUser = goodUser;
                using (new FunctionalConfigScope(username, fixtureId + 1, target, now))
                    Assert.That(QaIsolation.VerifyDatabaseMarker(db.Database.Connection, null), Is.False, "Wrong fixture binding.");
                var beforeCsrf = await db.Users.AsNoTracking().SingleAsync(u => u.Id == fixtureId);
                Assert.That(FunctionalQaPostGate.ValidationStatus(() => throw new HttpAntiForgeryException("synthetic")), Is.EqualTo(400));
                AssertFunctionalCsrfDenied();
                var afterCsrf = await db.Users.AsNoTracking().SingleAsync(u => u.Id == fixtureId);
                Assert.That(afterCsrf.SecurityStamp, Is.EqualTo(beforeCsrf.SecurityStamp));
                Assert.That(afterCsrf.ActiveSessionStamp, Is.EqualTo(beforeCsrf.ActiveSessionStamp));
                Assert.That(afterCsrf.ActiveSessionLastActivityAt, Is.EqualTo(beforeCsrf.ActiveSessionLastActivityAt));
                Assert.That(afterCsrf.LastSeenAt, Is.EqualTo(beforeCsrf.LastSeenAt));
                Assert.That(afterCsrf.UpdatedAt, Is.EqualTo(beforeCsrf.UpdatedAt));
                Assert.That(session.Current, Is.Null);
                Assert.That(await db.LoginTransferRequests.CountAsync(r => r.UserId == fixtureId), Is.Zero);
                var auth = new AccountOrchestratorService(db, session, new AuthProviderFactory(),
                    new AuthVerificationService(db, session));
                var wrongUser = await auth.SignInLocalAsync(new LoginViewModel
                {
                    UsernameOrEmail = "hs_khoi6", Password = password
                }, new LoginDeviceAttempt());
                Assert.That(wrongUser.IsSuccess, Is.False);
                var badPassword = await auth.SignInLocalAsync(new LoginViewModel
                {
                    UsernameOrEmail = username, Password = Guid.NewGuid().ToString("N")
                }, new LoginDeviceAttempt());
                Assert.That(badPassword.IsSuccess, Is.False);
                var signedIn = await auth.SignInLocalAsync(new LoginViewModel
                {
                    UsernameOrEmail = username, Password = password
                }, new LoginDeviceAttempt());
                Assert.That(signedIn.IsSuccess, Is.True);
                Assert.That(session.Current, Is.Not.Null);
                Assert.That(session.Current.Username, Is.EqualTo(username));
                var attempt = new LoginDeviceAttempt();
                var duplicate = await auth.SignInLocalAsync(new LoginViewModel
                {
                    UsernameOrEmail = username, Password = password
                }, attempt);
                Assert.That(duplicate.IsSuccess, Is.False);
                Assert.That(attempt.Token, Is.Null);
                Assert.That(await db.LoginTransferRequests.CountAsync(r => r.UserId == session.Current.UserId), Is.Zero);
            }
            // New DbContext verifies stored security stamp and session state against SQL.
            using (new FunctionalConfigScope(username, fixtureId, target, now))
            using (var db = OpenFunctionalFixture(sql.ConnectionString))
            {
                var verification = new AuthVerificationService(db, session);
                int originalId = session.Current.UserId;
                session.Current.UserId = originalId + 1;
                Assert.That((await verification.VerifyActiveSessionAsync(true, false)).IsSuccess, Is.False);
                Assert.That(verification.VerifyActiveSession(true, false).IsSuccess, Is.False);
                Assert.That(session.Current, Is.Not.Null);
                Assert.That(await new LoginDeviceGuardService(db).TouchAsync(session.Current, DateTime.UtcNow), Is.False);
                Assert.ThrowsAsync<InvalidOperationException>(async () => await new LoginDeviceGuardService(db).EndAsync(session.Current));
                session.Current.UserId = originalId;
                var verified = await verification.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
                Assert.That(verified.IsSuccess, Is.True);
                var auth = new AccountOrchestratorService(db, session, new AuthProviderFactory(), verification);
                await auth.SignOutAsync();
                Assert.That(session.Current, Is.Null);
                var user = await db.Users.AsNoTracking().SingleAsync(u => u.Username == username);
                Assert.That(user.ActiveSessionStamp, Is.Null);
                Assert.That(user.ActiveSessionLastActivityAt, Is.Null);
                Assert.That(await db.LoginTransferRequests.CountAsync(r => r.UserId == user.Id), Is.Zero);
            }
        }

        private static ItExamDbContext OpenFunctionalFixture(string connectionString)
        {
            var db = new ItExamDbContext();
            db.Database.Connection.ConnectionString = connectionString;
            return db;
        }

        private sealed class TestFunctionalSession : ISessionHelper
        {
            public UserSessionModel Current { get; private set; }
            public UserSessionModel GetCurrentSession() => Current;
            public void SetSession(UserSessionModel sessionModel) => Current = sessionModel;
            public void SetAuthCookie(UserSessionModel session) { }
            public void RenewAuthCookie(string username, TimeSpan minimumLifetime) { }
            public void ClearSession() => Current = null;
        }

        private static QaIsolation.FunctionalTarget NewDummyTarget() => new QaIsolation.FunctionalTarget
        {
            Host = "qa.example.invalid", PhysicalRoot = @"C:\isolated\fixture\testsite", DataSource = "sql.example.invalid",
            Catalog = "DisposableQaFixture", Login = "fixture_login", OriginalLogin = "fixture_login",
            DatabaseUser = "fixture_user", ServerName = "fixture_server", RunId = Guid.NewGuid(), NonceSha256 = new string('b', 64)
        };

        private sealed class FunctionalConfigScope : IDisposable
        {
            private readonly Func<string> _oldIsolation = QaIsolation.ReadSetting;
            private readonly Func<string, string> _oldFunctional = QaIsolation.ReadFunctionalSetting;
            private readonly Func<DateTime> _oldClock = QaIsolation.ReadUtcNow;
            private readonly Func<QaIsolation.FunctionalTarget, bool> _oldConnection = QaIsolation.ReadQaConnectionValid;
            private readonly Func<QaIsolation.FunctionalTarget, bool> _oldPhysicalRoot = QaIsolation.ReadPhysicalRootValid;
            private readonly Func<QaIsolation.FunctionalTarget> _oldTarget = QaIsolation.ReadTarget;
            public QaIsolation.FunctionalTarget Target { get; }
            public DateTime Now { get; }
            public string Username { get; }
            public string Header { get; }
            public Dictionary<string, string> Settings { get; } = new Dictionary<string, string>();

            public FunctionalConfigScope(string username = null, int id = 123, QaIsolation.FunctionalTarget target = null, DateTime? now = null)
            {
                Username = username ?? ("qa_auth_" + new string('a', 32));
                Target = target ?? NewDummyTarget();
                Now = now ?? new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                byte[] key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
                Header = Convert.ToBase64String(key).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                using (var sha = SHA256.Create())
                    Settings[QaIsolation.FunctionalDigestSetting] = BitConverter.ToString(sha.ComputeHash(key))
                        .Replace("-", "").ToLowerInvariant();
                Settings[QaIsolation.FunctionalModeSetting] = "true";
                Settings[QaIsolation.FunctionalUsernameSetting] = Username;
                Settings[QaIsolation.FunctionalUserIdSetting] = id.ToString(CultureInfo.InvariantCulture);
                Settings[QaIsolation.FunctionalIssuedSetting] = Utc(Now.AddSeconds(-1));
                Settings[QaIsolation.FunctionalExpiresSetting] = Utc(Now.AddMinutes(3));
                QaIsolation.ReadSetting = () => "true";
                QaIsolation.ReadFunctionalSetting = keyName => Settings.TryGetValue(keyName, out var value) ? value : null;
                QaIsolation.ReadUtcNow = () => Now;
                QaIsolation.ReadQaConnectionValid = _ => true;
                QaIsolation.ReadPhysicalRootValid = _ => true;
                QaIsolation.ReadTarget = () => Target;
            }

            public string Utc(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

            public void Dispose()
            {
                QaIsolation.ReadSetting = _oldIsolation;
                QaIsolation.ReadFunctionalSetting = _oldFunctional;
                QaIsolation.ReadUtcNow = _oldClock;
                QaIsolation.ReadQaConnectionValid = _oldConnection;
                QaIsolation.ReadPhysicalRootValid = _oldPhysicalRoot;
                QaIsolation.ReadTarget = _oldTarget;
            }
        }

        private sealed class NoNetworkHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                throw new AssertionException("External HTTP request during QA isolation.");
            }
        }
    }
}
