using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Drive.v3;
using Google.Apis.Http;
using Google.Apis.Services;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Practices;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class PracticeDriveTests
    {
        private const string StudentEmail = "student@example.edu";
        private const string Owner = @"{""id"":""owner"",""type"":""user"",""role"":""owner""}";
        private const string Student = @"{""id"":""student"",""type"":""user"",""role"":""writer"",""emailAddress"":""student@example.edu""}";
        private const string Public = @"{""id"":""public"",""type"":""anyone"",""role"":""reader""}";

        [Test]
        public void OnlyEmailVerifiedForThisGoogleSessionCanReceiveAWorkspaceGrant()
        {
            var session = new UserSessionModel
            {
                AuthProvider = AuthProviderType.Google, VerifiedGoogleSubject = "stable-id",
                VerifiedGoogleEmail = "new@example.edu"
            };
            Assert.That(PracticeWorkspaceService.IsCurrentPracticeGoogleEmail(session, "old@example.edu"), Is.False);
            Assert.That(PracticeWorkspaceService.IsCurrentPracticeGoogleEmail(session, "new@example.edu"), Is.True);
            session.AuthProvider = AuthProviderType.Local;
            Assert.That(PracticeWorkspaceService.IsCurrentPracticeGoogleEmail(session, "new@example.edu"), Is.False);
        }

        [Test]
        public void AnAlreadyLinkedAccountIsNotEligibleForAutomaticLinkingToANewGoogleIdentity()
        {
            var links = new[] { new UserLogin { UserId = 3, Provider = AuthProviderType.Google, ProviderKey = "stable-id" } }
                .AsQueryable();
            Assert.That(AccountOrchestratorService.GoogleLinksForUser(links, 3).Any(), Is.True);
            Assert.That(AccountOrchestratorService.GoogleLinksForUser(links, 4).Any(), Is.False);
        }

        [Test]
        public void MultipleLinksSelectOnlyTheGoogleIdentityUsedToSignIn()
        {
            var links = new[]
            {
                new UserLogin { UserId = 3, Provider = AuthProviderType.Google, ProviderKey = "first", ProviderEmail = "first@example.edu" },
                new UserLogin { UserId = 3, Provider = AuthProviderType.Google, ProviderKey = "second", ProviderEmail = "second@example.edu" },
                new UserLogin { UserId = 4, Provider = AuthProviderType.Google, ProviderKey = "other", ProviderEmail = "other@example.edu" }
            }.AsQueryable();
            var session = new UserSessionModel
            {
                UserId = 3, AuthProvider = AuthProviderType.Google, VerifiedGoogleSubject = "second",
                VerifiedGoogleEmail = "second@example.edu"
            };
            var selected = PracticeWorkspaceService.GoogleLinkForCurrentSession(links, session).Single();
            Assert.That(PracticeWorkspaceService.IsCurrentPracticeGoogleEmail(session, selected.ProviderEmail), Is.True);
            Assert.That(selected.ProviderEmail, Is.EqualTo("second@example.edu"));
            session.VerifiedGoogleSubject = "other";
            Assert.That(PracticeWorkspaceService.GoogleLinkForCurrentSession(links, session), Is.Empty);
        }

        [TestCase(null, CloudNativeDocType.Document, "document")]
        [TestCase("template", CloudNativeDocType.Spreadsheet, "spreadsheet")]
        public async Task CreatesOrCopiesPrivateWorkspaceForVerifiedStudentOnly(string templateId, CloudNativeDocType docType, string mimeSuffix)
        {
            var http = new FakeDriveHandler();
            if (templateId != null)
            {
                http.Expect("GET", "/files/template", PrivateFile("template", mimeSuffix));
                http.Expect("GET", "/files/template/permissions", Permissions(Owner));
            }

            http.Expect("POST", templateId == null ? "/files" : "/files/template/copy", PrivateFile("workspace", mimeSuffix),
                query: "ignoreDefaultVisibility=true", verifyBody: body =>
                {
                    Assert.That(body, Does.Contain(@"""writersCanShare"":false"));
                    Assert.That(body, Does.Contain(@"""parents"":[""root""]"));
                });
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
            http.Expect("POST", "/files/workspace/permissions", @"{""id"":""student""}", verifyBody: body =>
            {
                Assert.That(body, Does.Contain(@"""type"":""user"""));
                Assert.That(body, Does.Contain(@"""role"":""writer"""));
                Assert.That(body, Does.Contain(StudentEmail));
                Assert.That(body, Does.Not.Contain("anyone"));
            });
            using (var drive = NewDrive(http))
            {
                var result = await new GoogleDriveStorageProvider(() => drive)
                    .CreatePracticeFileAsync(templateId, "Practice", docType, StudentEmail);
                Assert.That(result.PermissionId, Is.EqualTo("u:student"));
                Assert.That(result.File.EmbedEditUrl, Does.Contain("/workspace/edit"));
                http.AssertDone();
            }
        }

        [Test]
        public void PublicTemplateIsNotCopiedAndExternalLinkIsNotFetchedOrChanged()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/template", PrivateFile("template"));
            http.Expect("GET", "/files/template/permissions", Permissions(Owner, Public));
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.ThrowsAsync<InvalidOperationException>(() =>
                    provider.CreatePracticeFileAsync("template", "Practice", CloudNativeDocType.Document, StudentEmail));
                Assert.ThrowsAsync<InvalidOperationException>(() =>
                    provider.CreatePracticeFileAsync("https://example.edu/material", "Practice", CloudNativeDocType.Document, StudentEmail));
                http.AssertDone();
            }
        }

        [Test]
        public void UnexpectedInheritedPublicPermissionStopsCreationBeforeSharing()
        {
            var http = new FakeDriveHandler();
            http.Expect("POST", "/files", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions", @"{""nextPageToken"":""page2"",""permissions"":[" + Owner + "]}");
            http.Expect("GET", "/files/workspace/permissions", Permissions(Public), query: "pageToken=page2");
            http.Expect("DELETE", "/files/workspace", null);
            using (var drive = NewDrive(http))
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => new GoogleDriveStorageProvider(() => drive)
                    .CreatePracticeFileAsync(null, "Practice", CloudNativeDocType.Document, StudentEmail));
                http.AssertDone();
            }
        }

        [Test]
        public async Task OwnerCanResumeAndSubmitAndSameSchoolTeacherCanGradeWithoutDriveGrant()
        {
            var http = new FakeDriveHandler();
            ExpectRoleUpdate(http, "writer");
            ExpectRoleUpdate(http, "reader");
            http.Expect("GET", "/files/workspace/export", "%PDF-test", query: "mimeType=application%2Fpdf");
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                var practice = new StudentPractice
                {
                    Id = 12, StudentId = 3, CloudFileId = "workspace", PermissionId = "u:student",
                    Topic = new PracticeTopic { SchoolId = 1, SubjectId = 7 },
                    Student = new AppUser { SchoolId = 1 }
                };
                var rows = new[] { practice }.AsQueryable();
                Assert.That(AccessScopeService.PracticesOwnedByStudent(rows, 3).Single(), Is.SameAs(practice));
                Assert.That(AccessScopeService.PracticesOwnedByStudent(rows, 4), Is.Empty);
                await provider.SetPracticeFileEditableAsync(practice.CloudFileId, practice.PermissionId, true, StudentEmail);
                await provider.SetPracticeFileEditableAsync(practice.CloudFileId, practice.PermissionId, false);
                practice.Status = PracticeStatus.Submitted;
                practice.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;

                var teacher = new UserSessionModel { Role = UserRole.Teacher, SchoolId = 1, UserId = 30 };
                var other = new UserSessionModel { Role = UserRole.Teacher, SchoolId = 2, UserId = 31 };
                Assert.That(AccessScopeService.StudentPracticesForStaff(rows, other, 7), Is.Empty);
                var review = AccessScopeService.StudentPracticesForStaff(rows, teacher, 7).Single();
                using (var stream = await provider.ExportPracticePdfAsync(review.CloudFileId, review.UsesPrivateStorage))
                using (var reader = new StreamReader(stream))
                {
                    Assert.That(await reader.ReadToEndAsync(), Is.EqualTo("%PDF-test"));
                }
                Assert.That(await PracticeWorkspaceService.ApplyGradeAsync(provider, review, teacher.UserId, 9m, "Good"),
                    Is.True);
                Assert.That(review.Status, Is.EqualTo(PracticeStatus.Graded));
                Assert.That(review.Score, Is.EqualTo(9m));
                Assert.That(review.GradedByUserId, Is.EqualTo(teacher.UserId));
                http.AssertDone();
            }
        }

        [Test]
        public void LegacyPermissionsAndMismatchedGoogleIdentitiesAreNeverUpdated()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student));
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.ThrowsAsync<InvalidOperationException>(() => provider.SetPracticeFileEditableAsync(
                    "legacy", "anyoneWithLink", false));
                Assert.ThrowsAsync<InvalidOperationException>(() => provider.SetPracticeFileEditableAsync(
                    "workspace", "u:student", true, "other@example.edu"));
                http.AssertDone();
            }
        }

        [Test]
        public async Task GradingAnOpenWorkspaceLocksOnlyTheNamedStudentGrant()
        {
            var http = new FakeDriveHandler();
            ExpectRoleUpdate(http, "reader");
            using (var drive = NewDrive(http))
            {
                var practice = new StudentPractice { CloudFileId = "workspace", PermissionId = "u:student" };
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.That(await PracticeWorkspaceService.ApplyGradeAsync(provider, practice, 30, 8m, null), Is.True);
                Assert.That(practice.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneViewOnly));
                Assert.That(practice.Status, Is.EqualTo(PracticeStatus.Graded));
                http.AssertDone();
            }
        }

        [Test]
        public async Task ResumingTransferredPausedFileClearsContentRestrictionBeforeGivingWriteAccess()
        {
            var http = new FakeDriveHandler();
            var lockedFile = PrivateFile("workspace").TrimEnd('}') + @",""contentRestrictions"":[{""readOnly"":true}]}";
            http.Expect("GET", "/files/workspace", lockedFile);
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student.Replace("writer", "reader")));
            http.Expect("PATCH", "/files/workspace", @"{""id"":""workspace""}",
                verifyBody: body => Assert.That(body, Does.Contain(@"""contentRestrictions"":[{""readOnly"":false}]")));
            http.Expect("PATCH", "/files/workspace/permissions/student", @"{""id"":""student""}",
                verifyBody: body => Assert.That(body, Does.Contain(@"""role"":""writer""")));
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                await provider.SetPracticeFileEditableAsync("workspace", "u:student", true, StudentEmail);
                http.AssertDone();
            }
        }

        [Test]
        public async Task ExamCaptureLocksTheStudentBeforeReadingAndExportingTheFile()
        {
            DateTime cutoff = DateTime.Now;
            var http = new FakeDriveHandler();
            ExpectRoleUpdate(http, "reader");
            http.Expect("GET", "/files/workspace", ModifiedFile(cutoff.AddMinutes(-1)), query: "fields=id%2CmodifiedTime");
            http.Expect("GET", "/files/workspace/export", "%PDF-exam", query: "mimeType=application%2Fpdf");
            var artifact = ExamArtifact();

            using (var drive = NewDrive(http))
                await ExamPracticeService.CaptureArtifactAsync(new GoogleDriveStorageProvider(() => drive), artifact, cutoff);

            http.AssertDone();
            Assert.That(artifact.CaptureError, Is.Null);
            Assert.That(artifact.CapturedAt, Is.Not.Null);
            Assert.That(System.Text.Encoding.ASCII.GetString(artifact.Content), Is.EqualTo("%PDF-exam"));
            var summary = ExamWorkflowService.ArtifactSummary.Compile()(artifact);
            Assert.That(summary.BlocksGrading, Is.False);
            Assert.That(ExamPracticeRules.ValidatePracticeGrade(PracticeAnswer(), summary, 2m), Is.Null);
        }

        [Test]
        public async Task ExamCaptureKeepsGradingPendingWhenTheLockFails()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace",
                @"{""id"":""workspace"",""mimeType"":""application/vnd.google-apps.document"",""ownedByMe"":false,""writersCanShare"":false}");
            var artifact = ExamArtifact();

            using (var drive = NewDrive(http))
                await ExamPracticeService.CaptureArtifactAsync(new GoogleDriveStorageProvider(() => drive), artifact, DateTime.Now);

            http.AssertDone();
            Assert.That(artifact.CaptureError, Does.StartWith("Không thu được bài làm"));
            Assert.That(artifact.CapturedAt, Is.Null);
            Assert.That(artifact.Content, Is.Null);
            var summary = ExamWorkflowService.ArtifactSummary.Compile()(artifact);
            Assert.That(summary.BlocksGrading, Is.True);
            foreach (decimal score in new[] { 0m, 3m })
                Assert.That(ExamPracticeRules.ValidatePracticeGrade(PracticeAnswer(), summary, score),
                    Is.EqualTo(ExamPracticeRules.NoVerifiedCopyMessage));
        }

        [Test]
        public async Task ExamCaptureKeepsGradingPendingForAnEditAfterTheCutoff()
        {
            DateTime cutoff = DateTime.Now.AddMinutes(-10);
            var http = new FakeDriveHandler();
            ExpectRoleUpdate(http, "reader");
            http.Expect("GET", "/files/workspace", ModifiedFile(cutoff.AddMinutes(5)), query: "fields=id%2CmodifiedTime");
            http.Expect("GET", "/files/workspace/export", "%PDF-late", query: "mimeType=application%2Fpdf");
            var artifact = ExamArtifact();

            using (var drive = NewDrive(http))
                await ExamPracticeService.CaptureArtifactAsync(new GoogleDriveStorageProvider(() => drive), artifact, cutoff);

            http.AssertDone();
            Assert.That(artifact.CaptureError, Does.StartWith("Tệp bị sửa lúc"));
            var summary = ExamWorkflowService.ArtifactSummary.Compile()(artifact);
            Assert.That(ExamPracticeRules.ValidatePracticeGrade(PracticeAnswer(), summary, 0m),
                Is.EqualTo(ExamPracticeRules.NoVerifiedCopyMessage));
        }

        private static ExamPracticeArtifact ExamArtifact()
        {
            return new ExamPracticeArtifact
            {
                AttemptId = 5, QuestionId = 9, SchoolId = 1, StudentId = 3,
                AppType = WorkspaceAppType.GoogleDocs, CloudFileId = "workspace", PermissionId = "u:student"
            };
        }

        private static ExamAttemptAnswer PracticeAnswer()
        {
            return new ExamAttemptAnswer { RequiresManualGrading = true, MaxScoreAtStart = 3m };
        }

        private static string ModifiedFile(DateTime local)
        {
            return @"{""id"":""workspace"",""modifiedTime"":""" +
                   local.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture) + @"""}";
        }

        private static void ExpectRoleUpdate(FakeDriveHandler http, string role)
        {
            http.Expect("GET", "/files/workspace", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student));
            http.Expect("PATCH", "/files/workspace/permissions/student", @"{""id"":""student""}", verifyBody: body =>
            {
                Assert.That(body, Does.Contain(@"""role"":""" + role + @""""));
                Assert.That(body, Does.Not.Contain("anyone"));
            });
        }

        private static DriveService NewDrive(FakeDriveHandler handler)
        {
            return new DriveService(new BaseClientService.Initializer { HttpClientFactory = new FakeFactory(handler) });
        }

        private static string PrivateFile(string id, string mimeSuffix = "document")
        {
            return @"{""id"":""" + id + @""",""mimeType"":""application/vnd.google-apps." + mimeSuffix +
                   @""",""ownedByMe"":true,""writersCanShare"":false}";
        }

        private static string Permissions(params string[] permissions)
        {
            return @"{""permissions"":[" + string.Join(",", permissions) + "]}";
        }

        private sealed class FakeFactory : HttpClientFactory
        {
            private readonly HttpMessageHandler _handler;
            internal FakeFactory(HttpMessageHandler handler) { _handler = handler; }
            protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) { return _handler; }
        }

        private sealed class FakeDriveHandler : HttpMessageHandler
        {
            private readonly Queue<Func<HttpRequestMessage, Task<HttpResponseMessage>>> _requests =
                new Queue<Func<HttpRequestMessage, Task<HttpResponseMessage>>>();

            internal void Expect(string method, string path, string response, string query = null, Action<string> verifyBody = null)
            {
                _requests.Enqueue(async request =>
                {
                    Assert.That(request.Method.Method, Is.EqualTo(method));
                    Assert.That(request.RequestUri.AbsolutePath, Does.EndWith(path));
                    if (query != null) Assert.That(request.RequestUri.Query, Does.Contain(query));
                    if (verifyBody != null)
                    {
                        if (request.Content.Headers.ContentEncoding.Contains("gzip"))
                        {
                            using (var zipped = await request.Content.ReadAsStreamAsync())
                            using (var reader = new StreamReader(new GZipStream(zipped, CompressionMode.Decompress)))
                            {
                                verifyBody(await reader.ReadToEndAsync());
                            }
                        }
                        else
                        {
                            verifyBody(await request.Content.ReadAsStringAsync());
                        }
                    }
                    return response == null
                        ? new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new StringContent("") }
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) };
                });
            }

            internal void AssertDone() { Assert.That(_requests, Is.Empty); }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Assert.That(_requests, Is.Not.Empty, "Unexpected Drive request " + request.Method + " " + request.RequestUri);
                return _requests.Dequeue()(request);
            }
        }
    }
}
