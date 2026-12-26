using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Mvc;
using itexam_v2.Controllers;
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

        private sealed class NoNetworkHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                throw new AssertionException("External HTTP request during QA isolation.");
            }
        }
    }
}
