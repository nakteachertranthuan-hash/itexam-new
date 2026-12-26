using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Mvc;
using System.Web.Routing;
using Google.Apis.Drive.v3;
using Google.Apis.Http;
using Google.Apis.Services;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Entities;
using itexam_v2.Services;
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
        [Test]
        public void GoogleEmailUpdateRejectsOtherUsersLocalLoginIdentifiers()
        {
            Assert.That(AccountOrchestratorService.WriteGoogleEmailSql,
                Does.Contain("Id <> @p1 AND (LOWER(Username) = @p0 OR LOWER(Email) = @p0)"));
        }

        [Test]
        public async Task LinkingGoogleUpdatesTheItExamEmailWithTheNormalizedAddress()
        {
            var user = new AppUser { Email = "generated@synthetic.test" };
            string writtenEmail = null;

            bool accepted = await AccountOrchestratorService.SyncGoogleEmailAsync(user, " New@synthetic.test ",
                isLatestLink: true, requireSync: true, tryWriteEmail: email =>
                {
                    writtenEmail = email;
                    return Task.FromResult(true);
                });

            Assert.That(accepted, Is.True);
            Assert.That(writtenEmail, Is.EqualTo("new@synthetic.test"));
            Assert.That(user.Email, Is.EqualTo(writtenEmail));
        }

        [TestCase(true, false)]
        [TestCase(false, true)]
        public async Task GoogleEmailConflictRefusesLinkButAllowsSignIn(bool requireSync, bool expectedAccepted)
        {
            var user = new AppUser { Email = "generated@synthetic.test" };

            bool accepted = await AccountOrchestratorService.SyncGoogleEmailAsync(user, "used@synthetic.test",
                isLatestLink: true, requireSync: requireSync, tryWriteEmail: _ => Task.FromResult(false));

            Assert.That(accepted, Is.EqualTo(expectedAccepted));
            Assert.That(user.Email, Is.EqualTo("generated@synthetic.test"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task GoogleEmailAlreadyOnTheAccountDoesNotRequireANewClaim(bool requireSync)
        {
            var user = new AppUser { Email = "Legacy@synthetic.test" };

            bool accepted = await AccountOrchestratorService.SyncGoogleEmailAsync(user, " legacy@synthetic.test ",
                isLatestLink: true, requireSync: requireSync, tryWriteEmail: _ => throw new InvalidOperationException());

            Assert.That(accepted, Is.True);
            Assert.That(user.Email, Is.EqualTo("Legacy@synthetic.test"));
        }

        [Test]
        public async Task SigningInWithAnOlderGoogleLinkDoesNotReplaceTheItExamEmail()
        {
            var user = new AppUser { Email = "latest@synthetic.test" };
            var linkedAt = new DateTime(2026, 12, 5);
            var older = new UserLogin { Id = 1, LinkedAt = linkedAt };
            var latest = new UserLogin { Id = 2, LinkedAt = linkedAt };
            var links = new[] { older, latest }.AsQueryable();

            Assert.That(AccountOrchestratorService.NewerGoogleLinks(links, older).Single(), Is.SameAs(latest));
            Assert.That(AccountOrchestratorService.NewerGoogleLinks(links, latest), Is.Empty);

            bool accepted = await AccountOrchestratorService.SyncGoogleEmailAsync(user, "older@synthetic.test",
                isLatestLink: false, requireSync: false, tryWriteEmail: _ => throw new InvalidOperationException());

            Assert.That(accepted, Is.True);
            Assert.That(user.Email, Is.EqualTo("latest@synthetic.test"));
        }

        private const string StudentEmail = "student@example.edu";
        private const string Owner = @"{""id"":""owner"",""type"":""user"",""role"":""owner""}";
        private const string Student = @"{""id"":""student"",""type"":""user"",""role"":""writer"",""emailAddress"":""student@example.edu""}";
        private const string Public = @"{""id"":""public"",""type"":""anyone"",""role"":""reader""}";
        private const string LinkWriter = @"{""id"":""anyoneWithLink"",""type"":""anyone"",""role"":""writer"",""allowFileDiscovery"":false}";

        [Test]
        public void ServiceAccountKeyLoadFailuresAreRetriedInsteadOfCachedUntilPoolRestart()
        {
            int calls = 0;
            var cache = GoogleDriveStorageProvider.CachedOnceLoaded(() =>
            {
                if (++calls == 1) throw new FileNotFoundException("not uploaded yet");
                return "loaded";
            });

            Assert.Throws<FileNotFoundException>(() => { var _ = cache.Value; });
            Assert.That(cache.Value, Is.EqualTo("loaded"));
            Assert.That(cache.Value, Is.EqualTo("loaded"));
            Assert.That(calls, Is.EqualTo(2));
        }

        [Test]
        public void ServiceAccountKeyFileResolvesConfiguredOrDefaultPathAndExplainsMissingFile()
        {
            string dir = Path.Combine(Path.GetTempPath(), "itexam-sa-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string requested = null;
                Func<string, string> mapPath = v => { requested = v; return Path.Combine(dir, Path.GetFileName(v)); };

                var missing = Assert.Throws<FileNotFoundException>(() =>
                    GoogleDriveStorageProvider.ResolveServiceAccountKeyFile(" ", mapPath));
                Assert.That(requested, Is.EqualTo("~/App_Data/keys_sa.json"));
                Assert.That(missing.Message, Does.Contain("keys_sa.json"));
                Assert.That(missing.Message, Does.Not.Contain(dir));

                string elsewhere = Path.Combine(dir, "secret-dir", "other.json");
                var missingAbsolute = Assert.Throws<FileNotFoundException>(() =>
                    GoogleDriveStorageProvider.ResolveServiceAccountKeyFile(elsewhere, mapPath));
                Assert.That(missingAbsolute.Message, Does.Not.Contain("secret-dir"));

                string key = Path.Combine(dir, "keys_sa.json");
                File.WriteAllText(key, "{}");
                Assert.That(GoogleDriveStorageProvider.ResolveServiceAccountKeyFile(" ~/App_Data/keys_sa.json ", mapPath),
                    Is.EqualTo(key));
                Assert.That(GoogleDriveStorageProvider.ResolveServiceAccountKeyFile(key, v => null), Is.EqualTo(key));
                Assert.That(GoogleDriveStorageProvider.ResolveServiceAccountKeyFile("/App_Data/keys_sa.json", mapPath),
                    Is.EqualTo(key));
                Assert.That(requested, Is.EqualTo("/App_Data/keys_sa.json"));
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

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
        public async Task CreatesOrCopiesWorkspaceWithTemporaryNamedAndLinkWriters(string templateId, CloudNativeDocType docType, string mimeSuffix)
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
            ExpectLinkWriterGrant(http);
            using (var drive = NewDrive(http))
            {
                var result = await new GoogleDriveStorageProvider(() => drive)
                    .CreatePracticeFileAsync(templateId, "Practice", docType, StudentEmail);
                Assert.That(result.PermissionId, Is.EqualTo("u:link:student"));
                Assert.That(result.File.EmbedEditUrl, Does.Contain("/workspace/edit"));
                http.AssertDone();
            }
        }

        [Test]
        public async Task StudentWithoutGoogleLinkCanOpenResumeAndLockAnOriginal()
        {
            var http = new FakeDriveHandler();
            http.Expect("POST", "/files", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
            ExpectLinkWriterGrant(http);
            http.Expect("GET", "/files/workspace", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
            ExpectLinkWriterGrant(http);
            http.Expect("GET", "/files/workspace", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, LinkWriter));
            http.Expect("DELETE", "/files/workspace/permissions/anyoneWithLink", "");
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
            http.Expect("GET", "/files/workspace", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));

            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                string email = PracticeWorkspaceService.SelectPracticeGoogleEmail(
                    new UserSessionModel { AuthProvider = AuthProviderType.Local, Role = UserRole.Student }, new List<UserLogin>());
                Assert.That(email, Is.Null);

                var result = await provider.CreatePracticeFileAsync(null, "Practice", CloudNativeDocType.Document, email);
                Assert.That(result.PermissionId, Is.EqualTo("u:link:"));
                Assert.That(result.File.EmbedEditUrl, Does.Contain("/workspace/edit"));
                Assert.That(await provider.OpenPracticeFileAsync("workspace", result.PermissionId, email),
                    Is.EqualTo(result.PermissionId));
                await provider.SetPracticeFileEditableAsync("workspace", result.PermissionId, editable: false);
                await provider.SetPracticeFileEditableAsync("workspace", result.PermissionId, editable: false);
                http.AssertDone();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SubmittedSheetDowngradesTheFileLinkAndCanBeRepairedAgain(bool inheritedWriter)
        {
            const string reader = @"{""id"":""anyoneWithLink"",""type"":""anyone"",""role"":""reader"",""allowFileDiscovery"":false,""permissionDetails"":[{""inherited"":false,""role"":""reader""}]}";
            string repairedReader = inheritedWriter
                ? reader.Replace(@"""role"":""reader"",""allowFileDiscovery""", @"""role"":""writer"",""allowFileDiscovery""")
                    .Replace("]}", @",{""inherited"":true,""role"":""writer""}]}")
                : reader;
            string sheet = PrivateFile("workspace", "spreadsheet");
            string lockedSheet = sheet.TrimEnd('}') + @",""contentRestrictions"":[{""readOnly"":true,""ownerRestricted"":true}]}";
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", sheet);
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student, LinkWriter));
            http.Expect("PATCH", "/files/workspace", lockedSheet, verifyBody: body =>
                Assert.That(body, Does.Contain(@"""readOnly"":true").And.Contain(@"""ownerRestricted"":true")));
            http.Expect("PATCH", "/files/workspace/permissions/anyoneWithLink", reader, verifyBody: AssertLinkReaderBody);
            http.Expect("DELETE", "/files/workspace/permissions/student", "");
            http.Expect("GET", "/files/workspace", lockedSheet);
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, repairedReader));
            if (!inheritedWriter)
            {
                http.Expect("GET", "/files/workspace", lockedSheet);
                http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, reader));
                http.Expect("GET", "/files/workspace", lockedSheet);
                http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, reader));
                http.Expect("GET", "/files/workspace", lockedSheet);
                http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, reader));
            }

            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                if (inheritedWriter)
                    Assert.ThrowsAsync<InvalidOperationException>(() => provider.SetSubmittedPracticeViewerAsync(
                        "workspace", "u:link:student", WorkspaceAppType.GoogleSheets));
                else
                {
                    await provider.SetSubmittedPracticeViewerAsync("workspace", "u:link:student", WorkspaceAppType.GoogleSheets);
                    await provider.SetSubmittedPracticeViewerAsync("workspace", "u:link:student", WorkspaceAppType.GoogleSheets);
                    Assert.That(await provider.GrantPracticeViewerAsync("workspace", "u:link:student", "teacher@example.edu"), Is.Null);
                }
                http.AssertDone();
            }
        }

        [Test]
        public async Task DrawingPreallocatedIdRecovers409OnlyForMatchingOwnerHashAndRequest()
        {
            var requestId = Guid.NewGuid();
            var bytes = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
            string hash = PracticeDrawingUploadOutbox.Digest(bytes);
            string metadata = StagedDrawingMetadata(requestId, hash);
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/generateIds", @"{""ids"":[""preallocated""]}", query: "count=1");
            http.Expect("GET", "/files/preallocated", DriveError(404, "notFound"), status: HttpStatusCode.NotFound);
            http.Expect("GET", "/files/folder", @"{""id"":""folder"",""mimeType"":""application/vnd.google-apps.folder"",""ownedByMe"":true,""writersCanShare"":false,""trashed"":false}");
            http.Expect("GET", "/files/folder/permissions", Permissions(Owner));
            http.Expect("POST", "/upload/drive/v3/files", DriveError(409, "conflict"), status: HttpStatusCode.Conflict,
                verifyBody: body => Assert.That(body, Does.Contain(@"""id"":""preallocated""").And.Contain(requestId.ToString("N")).And.Contain(hash)));
            http.Expect("GET", "/files/preallocated", metadata);
            http.Expect("GET", "/files/preallocated/permissions", Permissions(Owner));
            // Retry after lost ACK reconciles the same ID, never performs another POST or DELETE.
            http.Expect("GET", "/files/preallocated", metadata);
            http.Expect("GET", "/files/preallocated/permissions", Permissions(Owner));
            using (var slots = new SemaphoreSlim(1, 1))
            using (var drive = NewThrottledDrive(http, slots))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                var id = await provider.AllocateDrawingImageIdAsync(CancellationToken.None);
                Assert.That(id, Is.EqualTo("preallocated"));
                await provider.StoreDrawingImageOnceAsync(id, requestId, "folder", "synthetic.png", hash, bytes, CancellationToken.None);
                await provider.StoreDrawingImageOnceAsync(id, requestId, "folder", "synthetic.png", hash, bytes, CancellationToken.None);
                http.AssertDone();
            }
        }

        [Test]
        public void DrawingNeverUploadsIntoEffectivelySharedFolder()
        {
            var requestId = Guid.NewGuid();
            var bytes = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
            var hash = PracticeDrawingUploadOutbox.Digest(bytes);
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/preallocated", DriveError(404, "notFound"), status: HttpStatusCode.NotFound);
            http.Expect("GET", "/files/folder", @"{""id"":""folder"",""mimeType"":""application/vnd.google-apps.folder"",""ownedByMe"":true,""writersCanShare"":false,""trashed"":false}");
            http.Expect("GET", "/files/folder/permissions", Permissions(Owner,
                @"{""id"":""inherited"",""type"":""group"",""role"":""reader"",""permissionDetails"":[{""inherited"":true,""role"":""reader""}]}"));
            using (var drive = NewDrive(http))
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => new GoogleDriveStorageProvider(() => drive)
                    .StoreDrawingImageOnceAsync("preallocated", requestId, "folder", "synthetic.png", hash, bytes, CancellationToken.None));
                http.AssertDone();
            }
        }

        [Test]
        public void DrawingPreviousParentMustBelongToVerifiedOwnerOnlyPng()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/old-image", @"{""id"":""old-image"",""mimeType"":""image/png"",""ownedByMe"":false,""writersCanShare"":false,""trashed"":false,""parents"":[""unrelated""]}");
            using (var drive = NewDrive(http))
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => new GoogleDriveStorageProvider(() => drive)
                    .GetVerifiedDrawingParentAsync("old-image", Guid.NewGuid(), new string('0',64), CancellationToken.None));
                http.AssertDone();
            }
        }

        [TestCase("owner")]
        [TestCase("hash")]
        [TestCase("request")]
        public void DrawingNeverOverwritesOrDeletesUnrelatedPreallocatedId(string mismatch)
        {
            var id = Guid.NewGuid();
            var bytes = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
            var hash = PracticeDrawingUploadOutbox.Digest(bytes);
            var metadata = StagedDrawingMetadata(mismatch == "request" ? Guid.NewGuid() : id,
                mismatch == "hash" ? new string('0', 64) : hash);
            if (mismatch == "owner") metadata = metadata.Replace(@"""ownedByMe"":true", @"""ownedByMe"":false");
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/preallocated", metadata);
            http.Expect("GET", "/files/preallocated", metadata);
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.ThrowsAsync<InvalidOperationException>(() => provider.StoreDrawingImageOnceAsync("preallocated", id,
                    "folder", "synthetic.png", hash, bytes, CancellationToken.None));
                Assert.ThrowsAsync<InvalidOperationException>(() => provider.DeleteStagedDrawingAsync("preallocated", id, hash, CancellationToken.None));
                http.AssertDone();
            }
        }

        private static string StagedDrawingMetadata(Guid request, string hash) =>
            @"{""id"":""preallocated"",""mimeType"":""image/png"",""ownedByMe"":true,""writersCanShare"":false,""trashed"":false,
                ""size"":8,""sha256Checksum"":""" + hash + @""",""parents"":[""folder""],""appProperties"":{""itexamDrawingUpload"":""" +
                request.ToString("N") + @""",""itexamDrawingSha256"":""" + hash + @"""}}";

        [Test]
        public void DrawingQueueBudgetRejectsAtExactRowActiveAndByteLimits()
        {
            Assert.That(PracticeDrawingUploadOutbox.WithinBudget(9999,127,PracticeDrawingUploadOutbox.MaxPendingBytes-8,8), Is.True);
            Assert.That(PracticeDrawingUploadOutbox.WithinBudget(10000,0,0,8), Is.False);
            Assert.That(PracticeDrawingUploadOutbox.WithinBudget(0,128,0,8), Is.False);
            Assert.That(PracticeDrawingUploadOutbox.WithinBudget(0,0,PracticeDrawingUploadOutbox.MaxPendingBytes-7,8), Is.False);
            Assert.That(PracticeDrawingUploadOutbox.WithinBudget(0,0,0,ExamPracticeRules.MaxImageBytes+1), Is.False);
        }

        [Test]
        public void LeaseLossBeforeMutationDoesNotSendAnyDriveWrite()
        {
            var http = new FakeDriveHandler();
            using (var drive = NewDrive(http))
            using (var fence = new DriveMutationLease(_ => Task.FromResult(false), CancellationToken.None))
            {
                Assert.ThrowsAsync<DriveMutationLeaseLostException>(() => DriveRetry.ExecuteAsync(
                    drive.Permissions.Update(new Google.Apis.Drive.v3.Data.Permission { Role = "writer" }, "file", "permission"),
                    "permissions.update"));
                http.AssertDone();
            }
        }

        [Test]
        public void SuccessfulRemoteGrantAfterLeaseLossIsNotAcknowledged()
        {
            var http = new FakeDriveHandler();
            http.Expect("PATCH", "/files/file/permissions/permission", @"{""id"":""permission"",""role"":""writer""}");
            int checks = 0;
            using (var drive = NewDrive(http))
            using (var fence = new DriveMutationLease(_ => Task.FromResult(++checks == 1), CancellationToken.None))
            {
                Assert.ThrowsAsync<DriveMutationLeaseLostException>(() => DriveRetry.ExecuteAsync(
                    drive.Permissions.Update(new Google.Apis.Drive.v3.Data.Permission { Role = "writer" }, "file", "permission"),
                    "permissions.update"));
                Assert.That(checks, Is.EqualTo(2));
                http.AssertDone();
            }
        }

        [Test]
        public async Task CreateOnceRecoversLostReplyByPersistedRequestKey()
        {
            var http = new FakeDriveHandler();
            const string key = "synthetic-request-key";
            var file = PrivateFile("workspace").TrimEnd('}') + @",""appProperties"":{""itexamRequest"":""" + key + @"""}}";
            http.Expect("GET", "/files", @"{""files"":[]}");
            http.Expect("POST", "/files", DriveError(503, "backendError"), status: HttpStatusCode.ServiceUnavailable);
            http.Expect("GET", "/files", @"{""files"":[" + file + "]}");
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
            http.Expect("POST", "/files/workspace/permissions", LinkWriter);
            using (var slots = new SemaphoreSlim(1, 1))
            using (var drive = NewThrottledDrive(http, slots))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.ThrowsAsync<Google.GoogleApiException>(() => provider.CreatePracticeFileOnceAsync(key, null,
                    "synthetic", CloudNativeDocType.Document, null));
                var recovered = await provider.CreatePracticeFileOnceAsync(key, null, "synthetic", CloudNativeDocType.Document, null);
                Assert.That(recovered.File.CloudFileId, Is.EqualTo("workspace"));
                http.AssertDone();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [NonParallelizable]
        public async Task ExamWriterWindowDeniesNewGrantAndQuotaRetryAfterCutoff(bool retryCrossesCutoff)
        {
            const string key = "synthetic-cutoff";
            var http = new FakeDriveHandler();
            string file = PrivateFile("workspace").TrimEnd('}') + @",""appProperties"":{""itexamRequest"":""" + key + @"""}}";
            http.Expect("GET", "/files", @"{""files"":[" + file + "]}");
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
            if (retryCrossesCutoff)
                http.Expect("POST", "/files/workspace/permissions", DriveError(429, "rateLimitExceeded"),
                    status: (HttpStatusCode)429);
            int checks = 0;
            var previousDelay = DriveRetry.Delay;
            DriveRetry.Delay = _ => Task.CompletedTask;
            try
            {
                using (var slots = new SemaphoreSlim(1, 1))
                using (var drive = NewThrottledDrive(http, slots))
                using (var window = new PracticeWriterGrantWindow(_ => Task.FromResult(retryCrossesCutoff && ++checks == 1)))
                {
                    var result = await new GoogleDriveStorageProvider(() => drive).CreatePracticeFileOnceAsync(key, null,
                        "synthetic", CloudNativeDocType.Document, null);
                    Assert.That(result.File.CloudFileId, Is.EqualTo("workspace"), "Known owner copy returned for SQL closure.");
                    Assert.That(result.PermissionId, Is.EqualTo("u:link:"));
                    if (retryCrossesCutoff) Assert.That(checks, Is.EqualTo(2));
                    http.AssertDone(); // zero new POST after cutoff (including the retry)
                }
            }
            finally { DriveRetry.Delay = previousDelay; }
        }

        [Test]
        public void CreateOnceNeverDeletesPotentiallyEditedDuplicate()
        {
            var http = new FakeDriveHandler();
            const string key = "synthetic-request-key";
            var file = PrivateFile("workspace").TrimEnd('}') + @",""appProperties"":{""itexamRequest"":""" + key + @"""}}";
            http.Expect("GET", "/files", @"{""files"":[" + file + "," + file.Replace("workspace", "other") + "]}");
            using (var drive = NewDrive(http))
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => new GoogleDriveStorageProvider(() => drive)
                    .CreatePracticeFileOnceAsync(key, null, "synthetic", CloudNativeDocType.Document, null));
                http.AssertDone();
            }
        }

        [Test]
        public async Task ReopenRecoversLostNamedGrantReplyOnlyForVerifiedIdentity()
        {
            string file = PrivateFile("workspace");
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", file);
            // Marker has no named permission yet, but Drive create from the prior attempt committed.
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student));
            http.Expect("POST", "/files/workspace/permissions", LinkWriter,
                verifyBody: body => Assert.That(body, Does.Contain(@"""type"":""anyone""").And.Contain(@"""role"":""writer""")));
            using (var drive = NewDrive(http))
            {
                Assert.That(await new GoogleDriveStorageProvider(() => drive)
                    .OpenPracticeFileAsync("workspace", "u:link:", StudentEmail), Is.EqualTo("u:link:student"));
                http.AssertDone();
            }
        }

        [TestCase("writer")]
        [TestCase("commenter")]
        public void SubmittedReadbackRejectsEffectivePrivilegeOnLaterPermissionPage(string role)
        {
            string locked = OwnerLocked(PrivateFile("workspace"));
            string inherited = @"{""id"":""inherited"",""type"":""group"",""role"":""" + role +
                @""",""permissionDetails"":[{""inherited"":true,""role"":""" + role + @"""}]}";
            var http = new FakeDriveHandler();
            ExpectSubmittedReadback(http, "workspace", locked, Owner, UnlistedReader);
            http.Expect("GET", "/files/workspace", locked);
            http.Expect("GET", "/files/workspace/permissions",
                @"{""nextPageToken"":""page2"",""permissions"":[" + Owner + "," + UnlistedReader + "]}");
            http.Expect("GET", "/files/workspace/permissions", Permissions(inherited), query: "pageToken=page2");
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.ThrowsAsync<InvalidOperationException>(() =>
                    provider.SetSubmittedPracticeViewerAsync("workspace", "u:link:", WorkspaceAppType.GoogleDocs));
                http.AssertDone();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SuccessfulPatchIsNotProofOfOwnerContentRestriction(bool writersCanShare)
        {
            string initial = PrivateFile("workspace");
            string unsafeFile = writersCanShare
                ? OwnerLocked(initial).Replace(@"""writersCanShare"":false", @"""writersCanShare"":true")
                : initial;
            var http = new FakeDriveHandler();
            ExpectSubmittedReadback(http, "workspace", initial, Owner, UnlistedReader);
            http.Expect("PATCH", "/files/workspace", @"{""id"":""workspace""}");
            http.Expect("GET", "/files/workspace", unsafeFile);
            using (var drive = NewDrive(http))
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => new GoogleDriveStorageProvider(() => drive)
                    .SetSubmittedPracticeViewerAsync("workspace", "u:link:", WorkspaceAppType.GoogleDocs));
                http.AssertDone();
            }
        }

        [Test]
        public async Task ReaderCreateLostReplyReconcilesWithoutCreatingADuplicate()
        {
            string locked = OwnerLocked(PrivateFile("workspace"));
            var http = new FakeDriveHandler();
            ExpectSubmittedReadback(http, "workspace", locked, Owner);
            http.Expect("POST", "/files/workspace/permissions", DriveError(503, "backendError"), status: HttpStatusCode.ServiceUnavailable);
            // The remote mutation took effect despite the response being unavailable.
            ExpectSubmittedReadback(http, "workspace", locked, Owner, UnlistedReader);
            ExpectSubmittedReadback(http, "workspace", locked, Owner, UnlistedReader);
            using (var slots = new SemaphoreSlim(1, 1))
            using (var drive = NewThrottledDrive(http, slots))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.ThrowsAsync<Google.GoogleApiException>(() =>
                    provider.SetSubmittedPracticeViewerAsync("workspace", "u:link:", WorkspaceAppType.GoogleDocs));
                await provider.SetSubmittedPracticeViewerAsync("workspace", "u:link:", WorkspaceAppType.GoogleDocs);
                http.AssertDone();
            }
        }

        [Test]
        public async Task ReaderPublicationRepairsDiscoverableLinkAndPreservesInheritedReader()
        {
            var locked = OwnerLocked(PrivateFile("workspace"));
            const string inherited = @"{""id"":""inherited"",""type"":""group"",""role"":""reader"",""permissionDetails"":[{""inherited"":true,""role"":""reader""}]}";
            var http = new FakeDriveHandler();
            ExpectSubmittedReadback(http, "workspace", locked, Owner, inherited,
                UnlistedReader.Replace("false", "true"));
            http.Expect("PATCH", "/files/workspace/permissions/anyoneWithLink", UnlistedReader,
                verifyBody: AssertLinkReaderBody);
            ExpectSubmittedReadback(http, "workspace", locked, Owner, inherited, UnlistedReader);
            using (var drive = NewDrive(http))
            {
                await new GoogleDriveStorageProvider(() => drive)
                    .SetSubmittedPracticeViewerAsync("workspace", "u:link:", WorkspaceAppType.GoogleDocs);
                http.AssertDone();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SubmittedDrawingGetsADirectReaderGrantAndDownloadsRegardlessOfSharing(bool inheritedReader)
        {
            const string png = @"{""ownedByMe"":true,""writersCanShare"":false,""mimeType"":""image/png"",""contentRestrictions"":[{""readOnly"":true,""ownerRestricted"":true}]}";
            const string inherited = @"{""id"":""anyoneWithLink"",""type"":""anyone"",""role"":""reader"",""allowFileDiscovery"":false,""permissionDetails"":[{""inherited"":true,""role"":""reader""}]}";
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/drawing", png);
            http.Expect("GET", "/files/drawing/permissions", inheritedReader ? Permissions(Owner, inherited) : Permissions(Owner));
            http.Expect("POST", "/files/drawing/permissions", @"{""id"":""anyoneWithLink""}", verifyBody: body =>
            {
                AssertLinkReaderBody(body);
                Assert.That(body, Does.Contain(@"""type"":""anyone"""));
            });
            ExpectSubmittedReadback(http, "drawing", png, Owner, UnlistedReader);
            http.Expect("GET", "/files/drawing", png);
            http.Expect("GET", "/files/drawing", "drawing", query: "alt=media");

            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                await provider.SetSubmittedPracticeViewerAsync("drawing", null, WorkspaceAppType.DrawIO);
                Assert.That(Encoding.UTF8.GetString(await provider.DownloadPrivateImageAsync("drawing")), Is.EqualTo("drawing"));
                http.AssertDone();
            }
        }

        [Test]
        public async Task DrawingGradingCanUseTheProxyWhenTheDomainDeniesPublicLinksButRepairReportsFailure()
        {
            const string png = @"{""ownedByMe"":true,""writersCanShare"":false,""mimeType"":""image/png"",""contentRestrictions"":[{""readOnly"":true,""ownerRestricted"":true}]}";
            var http = new FakeDriveHandler();
            for (int attempt = 0; attempt < 2; attempt++)
            {
                http.Expect("GET", "/files/drawing", png);
                http.Expect("GET", "/files/drawing/permissions", Permissions(Owner));
                http.Expect("POST", "/files/drawing/permissions", DriveError(403, "domainPolicy"), status: HttpStatusCode.Forbidden);
                if (attempt == 0)
                    ExpectSubmittedReadback(http, "drawing", png, Owner);
            }

            using (var drive = NewDrive(http))
            {
                var practice = new StudentPractice { DrawingFileId = "drawing", AppType = WorkspaceAppType.DrawIO };
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.That(await PracticeWorkspaceService.ApplyGradeAsync(provider, practice, 30, 8m, null), Is.True);
                Assert.That(practice.Status, Is.EqualTo(PracticeStatus.Graded));
                Assert.That(practice.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneViewOnly));
                Assert.ThrowsAsync<Google.GoogleApiException>(() =>
                    PracticeWorkspaceService.PublishSubmittedFileAsync(provider, practice, allowPrivateDrawing: false));
                http.AssertDone();
            }
        }

        private static string WriterRecoveryMetadata(string marker = "request-a", bool owned = true)
        {
            return "{\"id\":\"workspace\",\"mimeType\":\"application/vnd.google-apps.document\"," +
                "\"ownedByMe\":" + (owned ? "true" : "false") + ",\"writersCanShare\":false,\"trashed\":false," +
                "\"appProperties\":{\"itexamRequest\":\"" + marker + "\"}}";
        }

        [Test]
        public async Task WriterRecoveryResolvesExactMarkerAndContainsOrphanOnlyKnownDirectGrants()
        {
            var metadata = WriterRecoveryMetadata();
            var locked = OwnerLocked(metadata);
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files", "{\"files\":[" + metadata + "]}", query: "itexamRequest");
            // After SQL ownership/reference proof, provider independently rechecks marker + owner.
            http.Expect("GET", "/files/workspace", metadata);
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student, LinkWriter));
            http.Expect("PATCH", "/files/workspace", locked);
            http.Expect("DELETE", "/files/workspace/permissions/anyoneWithLink", "");
            http.Expect("DELETE", "/files/workspace/permissions/student", "");
            http.Expect("GET", "/files/workspace", locked);
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.That(await provider.ResolveWriterIntentFileAsync("request-a", null, WorkspaceAppType.GoogleDocs,
                    CancellationToken.None), Is.EqualTo("workspace"));
                Assert.That(await provider.ContainWriterIntentAsync("request-a", "workspace", WorkspaceAppType.GoogleDocs,
                    null, PracticeWriterIntentJournal.IdentityHash(StudentEmail), false, CancellationToken.None), Is.True);
                http.AssertDone(); // no delete file, parent, or new public link
            }
        }

        [TestCase("other", true)]
        [TestCase("request-a", false)]
        public void WriterRecoveryRejectsWrongMarkerOrOwnerWithoutMutation(string marker, bool owned)
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", WriterRecoveryMetadata(marker, owned));
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.ThrowsAsync<InvalidOperationException>(() => provider.ContainWriterIntentAsync("request-a", "workspace",
                    WorkspaceAppType.GoogleDocs, null, null, false, CancellationToken.None));
                http.AssertDone();
            }
        }

        [Test]
        public void WriterRecoveryContainsPublicWriterDespiteUnknownInheritedRoleThenFailsClosed()
        {
            string metadata = WriterRecoveryMetadata();
            string locked = OwnerLocked(metadata);
            const string inheritedWriter = @"{""id"":""parent-group"",""type"":""group"",""role"":""writer"",""permissionDetails"":[{""inherited"":true,""role"":""writer""}]}";
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", metadata);
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, LinkWriter, inheritedWriter));
            http.Expect("PATCH", "/files/workspace", locked);
            http.Expect("PATCH", "/files/workspace/permissions/anyoneWithLink", UnlistedReader, verifyBody: AssertLinkReaderBody);
            http.Expect("GET", "/files/workspace", locked);
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, UnlistedReader, inheritedWriter));
            using (var drive = NewDrive(http))
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => new GoogleDriveStorageProvider(() => drive)
                    .ContainWriterIntentAsync("request-a", "workspace", WorkspaceAppType.GoogleDocs, null, null, true, CancellationToken.None));
                http.AssertDone();
            }
        }

        [Test]
        public void WriterRecoveryOwnerLock403StillAttemptsKnownLinkAndNeverClaimsProof()
        {
            string metadata = WriterRecoveryMetadata();
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", metadata);
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, LinkWriter, Student));
            http.Expect("PATCH", "/files/workspace", DriveError(403, "forbidden"), status: HttpStatusCode.Forbidden);
            http.Expect("DELETE", "/files/workspace/permissions/anyoneWithLink", "");
            http.Expect("DELETE", "/files/workspace/permissions/student", "");
            using (var drive = NewDrive(http))
            {
                Assert.ThrowsAsync<Google.GoogleApiException>(() => new GoogleDriveStorageProvider(() => drive)
                    .ContainWriterIntentAsync("request-a", "workspace", WorkspaceAppType.GoogleDocs, null,
                        PracticeWriterIntentJournal.IdentityHash(StudentEmail), false, CancellationToken.None));
                http.AssertDone();
            }
        }

        [Test]
        public void SubmittedDrawingContainsKnownPublicWriterDespiteInheritedCommenter()
        {
            const string png = @"{""ownedByMe"":true,""writersCanShare"":false,""mimeType"":""image/png""}";
            const string inheritedCommenter = @"{""id"":""group"",""type"":""group"",""role"":""commenter"",""permissionDetails"":[{""inherited"":true,""role"":""commenter""}]}";
            var http = new FakeDriveHandler();
            ExpectSubmittedReadback(http, "drawing", png, Owner, LinkWriter, inheritedCommenter);
            http.Expect("PATCH", "/files/drawing", OwnerLocked(png));
            http.Expect("PATCH", "/files/drawing/permissions/anyoneWithLink", UnlistedReader, verifyBody: AssertLinkReaderBody);
            ExpectSubmittedReadback(http, "drawing", OwnerLocked(png), Owner, UnlistedReader, inheritedCommenter);
            using (var drive = NewDrive(http))
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => new GoogleDriveStorageProvider(() => drive)
                    .SetSubmittedPracticeViewerAsync("drawing", null, WorkspaceAppType.DrawIO, allowPrivateDrawing: true));
                http.AssertDone(); // no parent/unknown grant mutation and no false publication
            }
        }

        [Test]
        public void FailedOwnerRestrictionStillAttemptsKnownPublicWriterDowngrade()
        {
            var file = PrivateFile("workspace");
            var http = new FakeDriveHandler();
            ExpectSubmittedReadback(http, "workspace", file, Owner, LinkWriter, Student);
            http.Expect("PATCH", "/files/workspace", DriveError(403, "forbidden"), status: HttpStatusCode.Forbidden);
            http.Expect("PATCH", "/files/workspace/permissions/anyoneWithLink", UnlistedReader, verifyBody: AssertLinkReaderBody);
            http.Expect("DELETE", "/files/workspace/permissions/student", "");
            http.Expect("GET", "/files/workspace", file);
            using (var drive = NewDrive(http))
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => new GoogleDriveStorageProvider(() => drive)
                    .SetSubmittedPracticeViewerAsync("workspace", "u:link:student", WorkspaceAppType.GoogleDocs));
                http.AssertDone();
            }
        }

        [Test]
        public void SubmittedRepairDoesNotPublishAFileWithAnUnexpectedWriter()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateFile("workspace", "spreadsheet"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student, LinkWriter));
            var locked = OwnerLocked(PrivateFile("workspace", "spreadsheet"));
            http.Expect("PATCH", "/files/workspace", locked);
            http.Expect("PATCH", "/files/workspace/permissions/anyoneWithLink", UnlistedReader, verifyBody: AssertLinkReaderBody);
            ExpectSubmittedReadback(http, "workspace", locked, Owner, Student, UnlistedReader);
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.ThrowsAsync<InvalidOperationException>(() =>
                    provider.SetSubmittedPracticeViewerAsync("workspace", "u:link:", WorkspaceAppType.GoogleSheets));
                http.AssertDone();
            }
        }

        [Test]
        public void LegacySharedDriveRepairDoesNotPublishAnInheritedOrganizer()
        {
            const string sheet = @"{""driveId"":""shared-drive"",""isAppAuthorized"":true,""mimeType"":""application/vnd.google-apps.spreadsheet"",""capabilities"":{""canModifyOwnerContentRestriction"":true}}";
            const string manager = @"{""id"":""manager"",""type"":""group"",""role"":""organizer"",""permissionDetails"":[{""inherited"":true,""role"":""organizer""}]}";
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/legacy", sheet, query: "supportsAllDrives=true");
            http.Expect("GET", "/files/legacy/permissions", Permissions(manager), query: "supportsAllDrives=true");
            http.Expect("PATCH", "/files/legacy", @"{""id"":""legacy""}", query: "supportsAllDrives=true", verifyBody: body =>
                Assert.That(body, Does.Contain(@"""readOnly"":true").And.Contain(@"""ownerRestricted"":true").And.Not.Contain("writersCanShare")));
            http.Expect("GET", "/files/legacy", OwnerLocked(sheet), query: "supportsAllDrives=true");
            http.Expect("GET", "/files/legacy/permissions", Permissions(manager), query: "supportsAllDrives=true");
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.ThrowsAsync<InvalidOperationException>(() =>
                    provider.SetSubmittedPracticeViewerAsync("legacy", "anyoneWithLink", WorkspaceAppType.GoogleSheets));
                http.AssertDone();
            }
        }

        [TestCase(false, "anyoneWithLink")]
        [TestCase(true, "u:link:")]
        public void SharedDriveRepairDoesNotModifyUnverifiedFilesOrExpandModernPracticeStorage(bool isAppAuthorized, string permissionId)
        {
            var http = new FakeDriveHandler();
            string sheet = @"{""driveId"":""shared-drive"",""isAppAuthorized"":" + (isAppAuthorized ? "true" : "false") +
                @",""mimeType"":""application/vnd.google-apps.spreadsheet""}";
            http.Expect("GET", "/files/workspace", sheet);
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.ThrowsAsync<InvalidOperationException>(() =>
                    provider.SetSubmittedPracticeViewerAsync("workspace", permissionId, WorkspaceAppType.GoogleSheets));
                http.AssertDone();
            }
        }

        [Test]
        public async Task LegacySubmittedSheetUsesItsOriginalDriveIdentity()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/legacy", PrivateFile("legacy", "spreadsheet"));
            http.Expect("GET", "/files/legacy/permissions", Permissions(Owner));
            http.Expect("PATCH", "/files/legacy", @"{""id"":""legacy""}");
            http.Expect("POST", "/files/legacy/permissions", @"{""id"":""anyoneWithLink""}", verifyBody: AssertLinkReaderBody);
            ExpectSubmittedReadback(http, "legacy", OwnerLocked(PrivateFile("legacy", "spreadsheet")), Owner, UnlistedReader);
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(
                    () => throw new AssertionException("Legacy files are not owned by the delegated account."),
                    getLegacyPracticeDrive: () => drive);
                await provider.SetSubmittedPracticeViewerAsync("legacy", "anyoneWithLink", WorkspaceAppType.GoogleSheets);
                http.AssertDone();
            }
        }

        private static void AssertLinkReaderBody(string body) =>
            Assert.That(body, Does.Contain(@"""role"":""reader""").And.Contain(@"""allowFileDiscovery"":false"));

        [Test]
        public void InheritedWriterPreventsPauseAndSubmittedPublication()
        {
            const string inheritedWriter = @"{""id"":""student"",""type"":""user"",""role"":""writer"",""permissionDetails"":[{""inherited"":true,""role"":""writer""}]}";
            const string inheritedDomain = @"{""id"":""school"",""type"":""domain"",""role"":""reader"",""permissionDetails"":[{""inherited"":true,""role"":""reader""}]}";
            string sheet = PrivateFile("workspace", "spreadsheet");
            string folderGrants = Permissions(Owner, inheritedWriter, inheritedDomain);
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", sheet);
            http.Expect("GET", "/files/workspace/permissions", folderGrants);
            http.Expect("GET", "/files/workspace/permissions", folderGrants);
            http.Expect("GET", "/files/workspace", sheet);
            http.Expect("GET", "/files/workspace/permissions", folderGrants);
            http.Expect("PATCH", "/files/workspace", OwnerLocked(sheet));
            ExpectSubmittedReadback(http, "workspace", OwnerLocked(sheet), Owner, inheritedWriter, inheritedDomain);
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.ThrowsAsync<InvalidOperationException>(() => provider.SetPracticeFileEditableAsync("workspace", "u:link:student", false));
                Assert.ThrowsAsync<InvalidOperationException>(() => provider.SetSubmittedPracticeViewerAsync("workspace", "u:link:student", WorkspaceAppType.GoogleSheets));
                http.AssertDone();
            }
        }

        [Test]
        public async Task LockRemovesBothStudentGrantsButRetainsTeacherReader()
        {
            const string teacher = @"{""id"":""teacher"",""type"":""user"",""role"":""reader"",""emailAddress"":""teacher@example.edu""}";
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, LinkWriter, Student, teacher));
            http.Expect("DELETE", "/files/workspace/permissions/anyoneWithLink", "");
            http.Expect("DELETE", "/files/workspace/permissions/student", "");
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, teacher));
            http.Expect("GET", "/files/workspace", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, teacher));

            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                await provider.SetPracticeFileEditableAsync("workspace", "u:link:student", editable: false);
                Assert.That(await provider.GrantPracticeViewerAsync("workspace", "u:link:student", "teacher@example.edu"),
                    Is.EqualTo("teacher"));
                Assert.ThrowsAsync<InvalidOperationException>(() =>
                    provider.GrantPracticeViewerAsync("workspace", "u:link:student", null));
                http.AssertDone();
            }
        }

        [TestCase(429, null, false)]
        [TestCase(429, null, true)]
        [TestCase(403, "rateLimitExceeded", false)]
        [TestCase(403, "userRateLimitExceeded", false)]
        [NonParallelizable]
        public async Task CopyRetriesOnlyQuotaAndHonorsRetryAfter(int status, string reason, bool dateHeader)
        {
            var http = PrepareCopy();
            var retryAfter = status == 429
                ? (dateHeader ? new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(3)) :
                    new RetryConditionHeaderValue(TimeSpan.FromSeconds(2)))
                : null;
            http.Expect("POST", "/files/template/copy", DriveError(status, reason),
                status: (HttpStatusCode)status, retryAfter: retryAfter);
            http.Expect("POST", "/files/template/copy", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
            ExpectLinkWriterGrant(http);

            var original = DriveRetry.Delay;
            var delays = new List<TimeSpan>();
            using (var slots = new SemaphoreSlim(1, 1))
            using (var drive = NewThrottledDrive(http, slots))
            {
                DriveRetry.Delay = delay =>
                {
                    Assert.That(slots.CurrentCount, Is.EqualTo(1), "No slot should be held during backoff.");
                    delays.Add(delay);
                    return Task.CompletedTask;
                };
                try
                {
                    var result = await new GoogleDriveStorageProvider(() => drive)
                        .CreatePracticeFileAsync("template", "Practice", CloudNativeDocType.Document, null);
                    Assert.That(result.File.CloudFileId, Is.EqualTo("workspace"));
                    Assert.That(delays.Count, Is.EqualTo(1));
                    if (status == 429) Assert.That(delays[0].TotalMilliseconds, Is.InRange(dateHeader ? 1500 : 2000, dateHeader ? 3000 : 2000));
                    else Assert.That(delays[0].TotalMilliseconds, Is.InRange(500, 749));
                    http.AssertDone();
                }
                finally { DriveRetry.Delay = original; }
            }
        }

        [TestCase(403, "insufficientFilePermissions")]
        [TestCase(503, "backendError")]
        [TestCase(429, null)]
        public void CopyIsNotReplayedOnPermanentOrAmbiguousErrorsOrBeyondBudget(int status, string reason)
        {
            var http = PrepareCopy();
            http.Expect("POST", "/files/template/copy", DriveError(status, reason), status: (HttpStatusCode)status,
                retryAfter: status == 429 ? new RetryConditionHeaderValue(TimeSpan.FromMinutes(1)) : null);
            using (var slots = new SemaphoreSlim(1, 1))
            using (var drive = NewThrottledDrive(http, slots))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                AsyncTestDelegate copy = async () => await provider.CreatePracticeFileAsync("template", "Practice",
                    CloudNativeDocType.Document, null);
                if (status == 429)
                    Assert.That(Assert.ThrowsAsync<DriveBusyException>(copy).Message, Is.EqualTo(DriveBusyException.UserMessage));
                else
                    Assert.That((int)Assert.ThrowsAsync<Google.GoogleApiException>(copy).HttpStatusCode, Is.EqualTo(status));
                Assert.That(slots.CurrentCount, Is.EqualTo(1));
                http.AssertDone();
            }
        }

        [Test]
        public async Task ThrottleReleasesSlotsOnTransportFailureAndCancellationButNotOnFailedAcquisition()
        {
            using (var slots = new SemaphoreSlim(1, 1))
            using (var cts = new CancellationTokenSource())
            using (var client = new HttpMessageInvoker(new DriveHttpClientFactory.ThrottledHandler(
                new DelegateHandler(async token =>
                {
                    if (!token.CanBeCanceled) throw new HttpRequestException("Transport failed.");
                    cts.Cancel();
                    await Task.Delay(Timeout.Infinite, token);
                    throw new InvalidOperationException();
                }), slots, TimeSpan.Zero)))
            using (var message = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid"))
            {
                Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(message, CancellationToken.None));
                Assert.That(slots.CurrentCount, Is.EqualTo(1));
                Assert.CatchAsync<OperationCanceledException>(() => client.SendAsync(message, cts.Token));
                Assert.That(slots.CurrentCount, Is.EqualTo(1));
                await slots.WaitAsync();
                Assert.ThrowsAsync<DriveBusyException>(() => client.SendAsync(message, CancellationToken.None));
                Assert.CatchAsync<OperationCanceledException>(() => client.SendAsync(message, cts.Token));
                Assert.That(slots.CurrentCount, Is.Zero);
                slots.Release();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ThrottleHoldsSlotUntilResponseIsDisposedOrStreamReachesEof(bool consumeStream)
        {
            using (var slots = new SemaphoreSlim(1, 1))
            using (var client = new HttpMessageInvoker(new DriveHttpClientFactory.ThrottledHandler(
                new DelegateHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new MemoryStream(new byte[] { 42 }))
                })), slots, TimeSpan.Zero)))
            using (var first = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/one"))
            using (var second = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/two"))
            using (var response = await client.SendAsync(first, CancellationToken.None))
            {
                Assert.That(slots.CurrentCount, Is.Zero);
                Assert.ThrowsAsync<DriveBusyException>(() => client.SendAsync(second, CancellationToken.None));
                if (consumeStream)
                {
                    using (var content = await response.Content.ReadAsStreamAsync())
                    {
                        var bytes = new byte[1];
                        Assert.That(await content.ReadAsync(bytes, 0, 1), Is.EqualTo(1));
                        Assert.That(slots.CurrentCount, Is.Zero);
                        Assert.That(await content.ReadAsync(bytes, 0, 1), Is.Zero);
                        Assert.That(slots.CurrentCount, Is.EqualTo(1));
                    }
                }
                response.Dispose();
                Assert.That(slots.CurrentCount, Is.EqualTo(1));
            }
        }

        [Test]
        public void AbandonedResponseContentReleasesItsSlotAtDeadline()
        {
            using (var slots = new SemaphoreSlim(0, 1))
            using (var content = new DriveHttpClientFactory.SlotContent(new StringContent("unused"),
                slots, TimeSpan.FromMilliseconds(20)))
            {
                Assert.That(SpinWait.SpinUntil(() => slots.CurrentCount == 1, 3000), Is.True);
                content.Dispose();
                Assert.That(slots.CurrentCount, Is.EqualTo(1));
            }
        }

        private static FakeDriveHandler PrepareCopy()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/template", PrivateFile("template"));
            http.Expect("GET", "/files/template/permissions", Permissions(Owner));
            return http;
        }

        private static string DriveError(int status, string reason) =>
            @"{""error"":{""code"":" + status + @",""message"":""Drive error"",""errors"":[{""reason"":""" + reason + @"""}]}}";

        private static DriveService NewThrottledDrive(FakeDriveHandler http, SemaphoreSlim slots)
        {
            var initializer = GoogleDriveStorageProvider.DriveInitializer(null, "Drive retry tests");
            initializer.HttpClientFactory = new FakeFactory(new DriveHttpClientFactory.ThrottledHandler(http, slots, TimeSpan.Zero));
            return new DriveService(initializer);
        }

        private sealed class DelegateHandler : HttpMessageHandler
        {
            private readonly Func<CancellationToken, Task<HttpResponseMessage>> _send;
            internal DelegateHandler(Func<CancellationToken, Task<HttpResponseMessage>> send) { _send = send; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                _send(cancellationToken);
        }

        private static void ExpectLinkWriterGrant(FakeDriveHandler http)
        {
            http.Expect("POST", "/files/workspace/permissions", LinkWriter, verifyBody: body =>
            {
                Assert.That(body, Does.Contain(@"""type"":""anyone"""));
                Assert.That(body, Does.Contain(@"""role"":""writer"""));
                Assert.That(body, Does.Contain(@"""allowFileDiscovery"":false"));
                Assert.That(body, Does.Not.Contain("emailAddress"));
            });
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
        public void PublicPermissionWithoutInheritanceDetailsStopsCreationBeforeSharing()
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
                Assert.That(AccessScopeService.StudentPracticesForStaff(rows, other, new[] { 7 }), Is.Empty);
                var review = AccessScopeService.StudentPracticesForStaff(rows, teacher, new[] { 7 }).Single();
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
        public async Task LockRetryAcceptsAnAlreadyReadOnlyStudentGrant()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student.Replace("writer", "reader")));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student.Replace("writer", "reader")));
            using (var drive = NewDrive(http))
            {
                await new GoogleDriveStorageProvider(() => drive)
                    .SetPracticeFileEditableAsync("workspace", "u:student", editable: false);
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
        public async Task GradingAnOpenWorkspaceLocksTheNamedStudentGrantAndSharesTheFileViewOnly()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student));
            http.Expect("PATCH", "/files/workspace", @"{""id"":""workspace""}");
            http.Expect("PATCH", "/files/workspace/permissions/student", @"{""id"":""student""}", verifyBody: body =>
                Assert.That(body, Does.Contain(@"""role"":""reader""").And.Not.Contain("anyone")));
            http.Expect("POST", "/files/workspace/permissions", @"{""id"":""anyoneWithLink""}", verifyBody: AssertLinkReaderBody);
            ExpectSubmittedReadback(http, "workspace", OwnerLocked(PrivateFile("workspace")), Owner, Student.Replace("writer", "reader"), UnlistedReader);
            using (var drive = NewDrive(http))
            {
                var practice = new StudentPractice { CloudFileId = "workspace", PermissionId = "u:student", AppType = WorkspaceAppType.GoogleDocs };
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

        [TestCase(false)]
        [TestCase(true)]
        public async Task ExamOutboxVerifiesBeforePublishingAndKeepsVerificationIfSharingFails(bool sharingDenied)
        {
            const string linkReader = @"{""id"":""anyoneWithLink"",""type"":""anyone"",""role"":""reader"",""allowFileDiscovery"":false}";
            string file = PrivateFile("workspace", "spreadsheet");
            string locked = file.Substring(0, file.Length - 1) + @",""contentRestrictions"":[{""readOnly"":true,""ownerRestricted"":true}]}";
            var artifact = ExamArtifact();
            artifact.AppType = WorkspaceAppType.GoogleSheets;
            artifact.PermissionId = "u:link:student";
            artifact.EditUrl = "editable";
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", file);
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student, LinkWriter));
            http.Expect("DELETE", "/files/workspace/permissions/student", "");
            http.Expect("DELETE", "/files/workspace/permissions/anyoneWithLink", "");
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
            var cutoff = DateTime.Now;
            http.Expect("GET", "/files/workspace", PrivateModifiedFile("workspace", cutoff.AddMinutes(-1)));
            http.Expect("GET", "/files/workspace/revisions", Revisions(Revision("on-time", cutoff.AddMinutes(-1))));
            http.Expect("GET", "/files/workspace", file);
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
            http.Expect("PATCH", "/files/workspace", locked,
                verifyBody: body => Assert.That(body, Does.Contain(@"""readOnly"":true").And.Contain(@"""ownerRestricted"":true")));
            http.Expect("POST", "/files/workspace/permissions", sharingDenied ? DriveError(403, "domainPolicy") : linkReader,
                status: sharingDenied ? HttpStatusCode.Forbidden : HttpStatusCode.OK, verifyBody: body =>
            {
                AssertLinkReaderBody(body);
                Assert.That(body, Does.Contain(@"""type"":""anyone"""));
            });
            if (!sharingDenied)
            {
                http.Expect("GET", "/files/workspace", locked);
                http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, linkReader));
                ExpectSubmittedReadback(http, "workspace", locked, Owner, linkReader);
                ExpectSubmittedReadback(http, "workspace", locked, Owner, linkReader);
            }

            using (var drive = NewDrive(http))
            {
                var storage = new GoogleDriveStorageProvider(() => drive);
                Assert.That(await ExamPracticeCaptureWorker.ProcessDriveAsync(storage, artifact, false, false, CancellationToken.None), Is.Null);
                var lockTime = artifact.DriveLockedAt;
                Assert.That(lockTime, Is.Not.Null);
                Assert.That(artifact.EditUrl, Is.Null);
                artifact.DriveVerificationCutoff = cutoff;
                Assert.That(await ExamPracticeCaptureWorker.ProcessDriveAsync(storage, artifact, true, false,
                    CancellationToken.None), Is.Null);
                Assert.That(artifact.DriveLockedAt, Is.EqualTo(lockTime));
                Assert.That(artifact.DriveVerifiedAtUtc, Is.Not.Null);
                Assert.That(artifact.CaptureError, Is.Null);
                if (!sharingDenied)
                    await ExamPracticeService.PublishSubmittedArtifactAsync(storage, artifact);
            }
            http.AssertDone();
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SubmittedExamDrawingKeepsCaptureWhenSharingIsDenied(bool sharingDenied)
        {
            const string png = @"{""ownedByMe"":true,""writersCanShare"":false,""mimeType"":""image/png"",""contentRestrictions"":[{""readOnly"":true,""ownerRestricted"":true}]}";
            var artifact = new ExamPracticeArtifact
            {
                AppType = WorkspaceAppType.DrawIO, DrawingFileId = "drawing", CapturedAt = DateTime.Now.AddMinutes(-1)
            };
            var capturedAt = artifact.CapturedAt;
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/drawing", png);
            http.Expect("GET", "/files/drawing/permissions", Permissions(Owner));
            http.Expect("POST", "/files/drawing/permissions",
                sharingDenied ? DriveError(403, "domainPolicy") : @"{""id"":""anyoneWithLink""}",
                status: sharingDenied ? HttpStatusCode.Forbidden : HttpStatusCode.OK, verifyBody: AssertLinkReaderBody);
            if (!sharingDenied) ExpectSubmittedReadback(http, "drawing", png, Owner, UnlistedReader);
            using (var drive = NewDrive(http))
                Assert.That(await ExamPracticeCaptureWorker.ProcessDriveAsync(new GoogleDriveStorageProvider(() => drive),
                    artifact, true, true, CancellationToken.None), Is.Null);
            Assert.That(artifact.CapturedAt, Is.EqualTo(capturedAt));
            Assert.That(artifact.CaptureError, Is.Null);
            Assert.That(artifact.DriveVerificationCutoff, Is.Null);
            http.AssertDone();
        }

        [Test]
        public async Task ExamCaptureLocksAndVerifiesWithoutExportingPdfByDefault()
        {
            DateTime cutoff = DateTime.Now;
            var http = new FakeDriveHandler();
            ExpectRoleUpdate(http, "reader");
            http.Expect("GET", "/files/workspace", PrivateModifiedFile("workspace", cutoff.AddMinutes(-1)));
            http.Expect("GET", "/files/workspace/revisions", Revisions(Revision("on-time", cutoff.AddMinutes(-1))));
            ExpectSubmittedExamPublish(http);
            var artifact = ExamArtifact();

            using (var drive = NewDrive(http))
                await ExamPracticeService.CaptureArtifactAsync(new GoogleDriveStorageProvider(() => drive), artifact, cutoff, cutoff.AddMinutes(10));

            http.AssertDone();
            Assert.That(artifact.CaptureError, Is.Null);
            Assert.That(artifact.CapturedAt, Is.Not.Null);
            Assert.That(artifact.Content, Is.Null);
            var summary = ExamWorkflowService.ArtifactSummary.Compile()(artifact);
            Assert.That(summary.HasPrivateDriveFile, Is.True);
            Assert.That(summary.HasPdfSnapshot, Is.False);
            Assert.That(summary.IsVerifiedOnTime, Is.True);
            Assert.That(summary.BlocksGrading, Is.False);
            Assert.That(ExamPracticeRules.ValidatePracticeGrade(PracticeAnswer(), summary, 2m), Is.Null);
        }

        [Test]
        public async Task ExamCaptureRetainsPdfExportWhenExplicitlyEnabled()
        {
            DateTime cutoff = DateTime.Now;
            var http = new FakeDriveHandler();
            ExpectRoleUpdate(http, "reader");
            http.Expect("GET", "/files/workspace", PrivateModifiedFile("workspace", cutoff.AddMinutes(-1)));
            http.Expect("GET", "/files/workspace/revisions", Revisions(Revision("on-time", cutoff.AddMinutes(-1))));
            ExpectSubmittedExamPublish(http);
            http.Expect("GET", "/files/workspace/export", "%PDF-exam", query: "mimeType=application%2Fpdf");
            var artifact = ExamArtifact();

            using (var drive = NewDrive(http))
                await ExamPracticeService.CaptureArtifactAsync(new GoogleDriveStorageProvider(() => drive), artifact, cutoff, cutoff.AddMinutes(10),
                    capturePdfSnapshot: true);

            http.AssertDone();
            Assert.That(artifact.CaptureError, Is.Null);
            Assert.That(artifact.CapturedAt, Is.Not.Null);
            Assert.That(System.Text.Encoding.ASCII.GetString(artifact.Content), Is.EqualTo("%PDF-exam"));
            var summary = ExamWorkflowService.ArtifactSummary.Compile()(artifact);
            Assert.That(summary.HasPdfSnapshot, Is.True);
            Assert.That(summary.BlocksGrading, Is.False);
            Assert.That(ExamPracticeRules.ValidatePracticeGrade(PracticeAnswer(), summary, 2m), Is.Null);
        }

        [Test]
        public async Task ExamPdfArchiveRetriesOne503WithSdkBackoffDisabled()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace/export", DriveError(503, "backendError"),
                status: HttpStatusCode.ServiceUnavailable, retryAfter: new RetryConditionHeaderValue(TimeSpan.FromSeconds(1)));
            http.Expect("GET", "/files/workspace/export", "%PDF-exam", query: "mimeType=application%2Fpdf");
            var artifact = ExamArtifact();
            using (var slots = new SemaphoreSlim(1, 1))
            using (var drive = NewThrottledDrive(http, slots))
                await ExamPracticeService.CapturePdfArchiveAsync(new GoogleDriveStorageProvider(() => drive), artifact);

            http.AssertDone();
            Assert.That(artifact.ContentType, Is.EqualTo("application/pdf"));
            Assert.That(Encoding.ASCII.GetString(artifact.Content), Is.EqualTo("%PDF-exam"));
        }

        [TestCase(0, 4)]
        [TestCase(249, 3)]
        [NonParallelizable]
        public void ExamPdfExportKeepsIoExceptionContractAfterExhausting503Retries(int jitter, int expectedAttempts)
        {
            var http = new FakeDriveHandler();
            for (int i = 0; i < expectedAttempts; i++)
                http.Expect("GET", "/files/workspace/export", DriveError(503, "backendError"),
                    status: HttpStatusCode.ServiceUnavailable);
            var originalDelay = DriveRetry.Delay;
            var originalJitter = DriveRetry.NextJitterMilliseconds;
            var waits = new List<TimeSpan>();
            using (var slots = new SemaphoreSlim(1, 1))
            using (var drive = NewThrottledDrive(http, slots))
            {
                try
                {
                    DriveRetry.NextJitterMilliseconds = () => jitter;
                    DriveRetry.Delay = wait =>
                    {
                        Assert.That(slots.CurrentCount, Is.EqualTo(1), "No slot should be held during backoff.");
                        waits.Add(wait);
                        return Task.CompletedTask;
                    };
                    var error = Assert.ThrowsAsync<IOException>(() => new GoogleDriveStorageProvider(() => drive)
                        .ExportPracticePdfAsync("workspace", usesPrivateStorage: true));
                    Assert.That(error.InnerException, Is.TypeOf<Google.GoogleApiException>());
                    Assert.That(((Google.GoogleApiException)error.InnerException).HttpStatusCode,
                        Is.EqualTo(HttpStatusCode.ServiceUnavailable));
                    Assert.That(slots.CurrentCount, Is.EqualTo(1));
                    // 0ms jitter: all four attempts, 3500ms planned wait.
                    // 249ms jitter: fourth attempt would require 4247ms, exceeding the 4s wait budget.
                    Assert.That(waits.Select(wait => wait.TotalMilliseconds),
                        Is.EqualTo(jitter == 0 ? new[] { 500d, 1000d, 2000d } : new[] { 749d, 1249d }));
                    Assert.That(waits.Sum(wait => wait.TotalMilliseconds), Is.LessThanOrEqualTo(4000));
                    if (jitter == 0)
                        Assert.That(expectedAttempts, Is.EqualTo(DriveRetry.MaxAttempts));
                    http.AssertDone();
                }
                finally
                {
                    DriveRetry.Delay = originalDelay;
                    DriveRetry.NextJitterMilliseconds = originalJitter;
                }
            }
        }

        [Test]
        public async Task ExamCaptureKeepsGradingPendingWhenTheLockFails()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace",
                @"{""id"":""workspace"",""mimeType"":""application/vnd.google-apps.document"",""ownedByMe"":false,""writersCanShare"":false}");
            var artifact = ExamArtifact();

            using (var drive = NewDrive(http))
                await ExamPracticeService.CaptureArtifactAsync(new GoogleDriveStorageProvider(() => drive), artifact, DateTime.Now, DateTime.Now.AddMinutes(10));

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
            http.Expect("GET", "/files/workspace", PrivateModifiedFile("workspace", cutoff.AddMinutes(5)));
            http.Expect("GET", "/files/workspace/revisions", Revisions(Revision("late", cutoff.AddMinutes(5))));
            var artifact = ExamArtifact();

            using (var drive = NewDrive(http))
            {
                artifact.DriveVerificationCutoff = cutoff;
                Assert.That(await ExamPracticeCaptureWorker.ProcessDriveAsync(new GoogleDriveStorageProvider(() => drive),
                    artifact, true, false, CancellationToken.None), Is.Not.Null);
            }

            http.AssertDone();
            Assert.That(artifact.CaptureError, Does.Contain("người chỉnh sửa ẩn danh").And.Contain("sau giờ nộp"));
            var summary = ExamWorkflowService.ArtifactSummary.Compile()(artifact);
            Assert.That(ExamPracticeRules.ValidatePracticeGrade(PracticeAnswer(), summary, 0m),
                Is.EqualTo(ExamPracticeRules.NoVerifiedCopyMessage));
        }

        [TestCase(null, false, false)]
        [TestCase("{\"id\":\"link\",\"type\":\"anyone\",\"role\":\"reader\",\"allowFileDiscovery\":false}", true, false)]
        [TestCase("{\"id\":\"link\",\"type\":\"anyone\",\"role\":\"reader\",\"allowFileDiscovery\":false,\"permissionDetails\":[{\"inherited\":true,\"role\":\"reader\"}]}", false, false)]
        [TestCase("{\"id\":\"link\",\"type\":\"anyone\",\"role\":\"writer\",\"allowFileDiscovery\":false}", false, true)]
        [TestCase("{\"id\":\"link\",\"type\":\"anyone\",\"role\":\"reader\",\"allowFileDiscovery\":true}", false, true)]
        public async Task GoogleViewerOptionsRequireAnExistingDirectUnlistedReader(string link, bool expected, bool invalid)
        {
            DateTime cutoff = DateTime.Now.AddMinutes(-10);
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", OwnerLocked(PrivateModifiedFile("workspace", cutoff.AddMinutes(-1))));
            http.Expect("GET", "/files/workspace/revisions", Revisions(Revision("on-time", cutoff.AddMinutes(-1))));
            http.Expect("GET", "/files/workspace/permissions", link == null ? Permissions(Owner) : Permissions(Owner, link));
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                if (invalid)
                    Assert.ThrowsAsync<InvalidOperationException>(() => provider.HasLockedPracticeLinkReaderAsync("workspace", "u:link:", cutoff));
                else
                    Assert.That(await provider.HasLockedPracticeLinkReaderAsync("workspace", "u:link:", cutoff), Is.EqualTo(expected));
            }
            http.AssertDone();
        }

        [Test]
        public async Task PracticeGoogleViewerCheckCanUseTheLockedPermissionWithoutAnExamCutoff()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateFile("workspace", "presentation"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student.Replace("writer", "reader")));
            using (var drive = NewDrive(http))
                Assert.That(await new GoogleDriveStorageProvider(() => drive)
                    .HasLockedPracticeLinkReaderAsync("workspace", "u:student"), Is.False);
            http.AssertDone();
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ExamInlineExportChecksRevisionsAndNeverWritesDrivePermissions(bool lateEdit)
        {
            DateTime cutoff = DateTime.Now.AddMinutes(-10);
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateModifiedFile("workspace", cutoff.AddMinutes(lateEdit ? 5 : -1)));
            http.Expect("GET", "/files/workspace/revisions",
                Revisions(Revision("revision", cutoff.AddMinutes(lateEdit ? 5 : -1))));
            if (!lateEdit)
            {
                http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
                http.Expect("GET", "/files/workspace/export", "%PDF-1.4", query: "application%2Fpdf");
            }

            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                if (lateEdit)
                {
                    Assert.ThrowsAsync<InvalidOperationException>(() => provider.ExportLockedPracticeAsync(
                        "workspace", "u:link:", "application/pdf", cutoff));
                }
                else
                {
                    using (var stream = await provider.ExportLockedPracticeAsync("workspace", "u:link:", "application/pdf", cutoff))
                    using (var reader = new StreamReader(stream))
                        Assert.That(reader.ReadToEnd(), Is.EqualTo("%PDF-1.4"));
                }
            }
            http.AssertDone();
        }

        [Test]
        public async Task ExamZipDownloadsBinaryWithoutConversionAndExportsVerifiedNativeSheets()
        {
            var http = new FakeDriveHandler();
            DateTime cutoff = DateTime.Now.AddMinutes(-10);
            http.Expect("GET", "/files/binary",
                @"{""name"":""Upload.odt"",""mimeType"":""application/vnd.oasis.opendocument.text"",""ownedByMe"":true}");
            http.Expect("GET", "/files/binary", PrivateModifiedFile("binary", cutoff.AddMinutes(-1)));
            http.Expect("GET", "/files/binary/revisions", Revisions());
            http.Expect("GET", "/files/binary/permissions", Permissions(Owner));
            http.Expect("GET", "/files/binary", "original-bytes", query: "alt=media");

            http.Expect("GET", "/files/workspace",
                @"{""name"":""Bảng tính"",""mimeType"":""application/vnd.google-apps.spreadsheet"",""ownedByMe"":true}");
            for (int i = 0; i < 2; i++)
            {
                http.Expect("GET", "/files/workspace", PrivateModifiedFile("workspace", cutoff.AddMinutes(-1)));
                http.Expect("GET", "/files/workspace/revisions", Revisions(Revision("locked", cutoff.AddMinutes(-1))));
                http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
                if (i == 0)
                    http.Expect("GET", "/files/workspace/export", "xlsx-bytes",
                        query: "mimeType=application%2Fvnd.openxmlformats-officedocument.spreadsheetml.sheet");
            }

            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                var binary = await provider.DownloadExamSubmissionAsync("binary", false, "u:link:", cutoff, null,
                    () => new MemoryStream());
                Assert.That(binary.FileName, Is.EqualTo("Upload.odt"));
                using (var reader = new StreamReader(binary.Content))
                    Assert.That(reader.ReadToEnd(), Is.EqualTo("original-bytes"));

                var sheet = await provider.DownloadExamSubmissionAsync("workspace", false, "u:link:", cutoff, "locked",
                    () => new MemoryStream());
                Assert.That(sheet.FileName, Is.EqualTo("Bảng tính.xlsx"));
                using (var reader = new StreamReader(sheet.Content))
                    Assert.That(reader.ReadToEnd(), Is.EqualTo("xlsx-bytes"));
            }
            http.AssertDone();
        }

        [Test]
        public async Task PracticeClassScopeDoesNotUseClassHistoryWhenStudentScopeDeniesUnrecordedClass()
        {
            var teacher = new UserSessionModel { Role = UserRole.Teacher, SchoolId = 1 };
            var practice = new StudentPractice
            {
                StudentId = 6,
                Student = new AppUser { ClassId = 8, SchoolId = 1 }
            };
            var scope = new PracticeClassScope();

            Assert.That(await AccessScopeService.CanAccessPracticeClassAsync(scope, teacher, practice, true), Is.False);
            practice.ClassId = 7;
            Assert.That(await AccessScopeService.CanAccessPracticeClassAsync(scope, teacher, practice, true), Is.True);
        }

        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(false, true)]
        public async Task OriginalPracticeZeroOpensInAppAndOnlySharedSlidesRedirect(bool hasReader, bool driveUnavailable)
        {
            var grants = new OriginalPracticeGrants(WorkspaceAppType.GoogleSlides);
            const string reader = @"{""id"":""link"",""type"":""anyone"",""role"":""reader"",""allowFileDiscovery"":false}";
            var http = new FakeDriveHandler();
            for (int i = 0; i < 2; i++)
            {
                http.Expect("GET", "/files/workspace",
                    driveUnavailable ? DriveError(403, "forbidden") : OwnerLocked(PrivateFile("workspace", "presentation")),
                    status: driveUnavailable ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
                if (!driveUnavailable)
                    http.Expect("GET", "/files/workspace/permissions", hasReader ? Permissions(Owner, reader) : Permissions(Owner));
            }
            using (var drive = NewDrive(http))
            using (var controller = NewOriginalController(grants, new GoogleDriveStorageProvider(() => drive)))
            {
                var page = (ViewResult)await controller.OpenOriginalFile(0, returnUrl: "/TeacherDashboard");
                Assert.That(page.ViewName, Is.EqualTo("Review"));
                Assert.That(((StudentPractice)page.Model).Id, Is.Zero);
                Assert.That(page.ViewData["HasGoogleLink"], Is.True);
                Assert.That(page.ViewData["HasOriginalLinkReader"], Is.EqualTo(driveUnavailable ? (bool?)null : hasReader));
                Assert.That(grants.NamedGrants, Is.Zero);

                var raw = await controller.OpenOriginalFile(0, raw: true, returnUrl: "/TeacherDashboard");
                if (hasReader)
                    Assert.That(((RedirectResult)raw).Url, Is.EqualTo("https://docs.google.com/presentation/d/workspace/view"));
                else
                    Assert.That(raw, Is.TypeOf<ViewResult>());
                Assert.That(grants.NamedGrants, Is.Zero);

                grants.Access.Data.Practice.AppType = WorkspaceAppType.GoogleDocs;
                Assert.That(await controller.OpenOriginalFile(0, raw: true), Is.TypeOf<HttpNotFoundResult>());
                Assert.That(grants.NamedGrants, Is.Zero);
                Assert.That(await controller.OpenOriginalFile(null), Is.TypeOf<HttpNotFoundResult>());
            }
            http.AssertDone();
        }

        [Test]
        public async Task OriginalPracticeLinkGateAppliesToPageAndEveryContentFormat()
        {
            var grants = new OriginalPracticeGrants(WorkspaceAppType.GoogleDocs);
            grants.Access.Data.HasGoogleLink = false;
            using (var controller = NewOriginalController(grants))
            {
                var page = (ViewResult)await controller.OpenOriginalFile(0, returnUrl: "/TeacherDashboard");
                Assert.That(page.ViewData["HasGoogleLink"], Is.False);
                Assert.That(await controller.OriginalFileContent(0), Is.TypeOf<HttpNotFoundResult>());
                Assert.That(await controller.OriginalFileContent(0, pdf: true), Is.TypeOf<HttpNotFoundResult>());
                grants.Access = model_Result<OriginalPracticeAccess>.Fail("Out of scope");
                Assert.That(await controller.OriginalFileContent(0), Is.TypeOf<HttpNotFoundResult>());
                Assert.That(grants.NamedGrants, Is.Zero);
            }
        }

        [TestCase(PracticeStatus.InProgress, WorkspaceAccessMode.AnyoneCanEdit, false)]
        [TestCase(PracticeStatus.InProgress, WorkspaceAccessMode.AnyoneViewOnly, false)]
        [TestCase(PracticeStatus.Submitted, WorkspaceAccessMode.AnyoneViewOnly, true)]
        [TestCase(PracticeStatus.Graded, WorkspaceAccessMode.AnyoneViewOnly, true)]
        public void TeacherReviewPdfKeepsLegacyExportForOpenAndPausedWork(
            PracticeStatus status, WorkspaceAccessMode mode, bool requiresOriginalAccess)
        {
            var practice = new StudentPractice { PermissionId = "u:link:", Status = status, AccessMode = mode };
            Assert.That(PracticeController.ReviewPdfRequiresOriginalAccess(practice), Is.EqualTo(requiresOriginalAccess));
        }

        [TestCase(UserRole.Teacher, WorkspaceAppType.GoogleDocs, true, PracticeStatus.Submitted, true, true)]
        [TestCase(UserRole.Teacher, WorkspaceAppType.GoogleSlides, true, PracticeStatus.Graded, true, true)]
        [TestCase(UserRole.Student, WorkspaceAppType.GoogleDocs, true, PracticeStatus.Submitted, true, false)]
        [TestCase(UserRole.Teacher, WorkspaceAppType.DrawIO, true, PracticeStatus.Submitted, true, false)]
        [TestCase(UserRole.Teacher, WorkspaceAppType.GoogleDocs, false, PracticeStatus.Submitted, true, false)]
        [TestCase(UserRole.Teacher, WorkspaceAppType.GoogleDocs, true, PracticeStatus.InProgress, true, false)]
        [TestCase(UserRole.Teacher, WorkspaceAppType.GoogleDocs, true, PracticeStatus.Submitted, false, false)]
        public void ReviewOnlyAutoOpensTeacherPrivateLockedGoogleFiles(
            UserRole role, WorkspaceAppType appType, bool privateStorage, PracticeStatus status, bool locked, bool autoOpens)
        {
            var practice = new StudentPractice
            {
                AppType = appType,
                PermissionId = privateStorage ? "u:link:" : null,
                Status = status,
                AccessMode = locked ? WorkspaceAccessMode.AnyoneViewOnly : WorkspaceAccessMode.AnyoneCanEdit,
                ClosedOrSubmittedAt = DateTime.Now
            };
            Assert.That(PracticeController.CanAutoOpenOriginal(practice, new UserSessionModel { Role = role }),
                Is.EqualTo(autoOpens));
        }

        [TestCase(WorkspaceAppType.GoogleDocs, false, "application/zip")]
        [TestCase(WorkspaceAppType.GoogleSheets, false, "application/zip")]
        [TestCase(WorkspaceAppType.GoogleSlides, false, "application/pdf")]
        [TestCase(WorkspaceAppType.GoogleDocs, true, "application/pdf")]
        [TestCase(WorkspaceAppType.DrawIO, false, null)]
        public void OriginalPreviewSelectsExportByType(WorkspaceAppType appType, bool pdf, string mimeType)
        {
            Assert.That(PracticeOriginalPreview.GetExportMimeType(appType, pdf), Is.EqualTo(mimeType));
        }

        [Test]
        public async Task OriginalPdfReadsPrivateLockedFileWithoutWritingDrivePermissions()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateFile("workspace", "presentation"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
            http.Expect("GET", "/files/workspace/export", "%PDF-1.4", query: "application%2Fpdf");
            using (var drive = NewDrive(http))
            using (var controller = NewOriginalController(new OriginalPracticeGrants(WorkspaceAppType.GoogleSlides),
                new GoogleDriveStorageProvider(() => drive)))
            {
                var result = (FileStreamResult)await controller.OriginalFileContent(0);
                using (var reader = new StreamReader(result.FileStream))
                {
                    Assert.That(reader.ReadToEnd(), Is.EqualTo("%PDF-1.4"));
                }
                Assert.That(result.ContentType, Is.EqualTo("application/pdf"));
                http.AssertDone();
            }
        }

        [Test]
        public async Task OriginalHtmlExportFailureReturnsPlainText502AndPdfRemainsAvailable()
        {
            var http = new FakeDriveHandler();
            for (int i = 0; i < 2; i++)
            {
                http.Expect("GET", "/files/workspace", PrivateFile("workspace"));
                http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
                if (i == 0)
                {
                    http.Expect("GET", "/files/workspace/export", @"{""error"":{""message"":""Export failed""}}",
                        query: "application%2Fzip", status: HttpStatusCode.BadRequest);
                }
                else
                {
                    http.Expect("GET", "/files/workspace/export", "%PDF-1.4", query: "application%2Fpdf");
                }
            }
            using (var drive = NewDrive(http))
            using (var controller = NewOriginalController(new OriginalPracticeGrants(WorkspaceAppType.GoogleDocs),
                new GoogleDriveStorageProvider(() => drive)))
            {
                var failed = (ContentResult)await controller.OriginalFileContent(0);
                Assert.That(controller.Response.StatusCode, Is.EqualTo(502));
                Assert.That(failed.ContentType, Is.EqualTo("text/plain"));
                Assert.That(failed.Content, Does.Contain("PDF dự phòng").And.Not.Contain("Export failed"));

                var pdf = (FileStreamResult)await controller.OriginalFileContent(0, pdf: true);
                using (pdf.FileStream)
                    Assert.That(pdf.ContentType, Is.EqualTo("application/pdf"));
                http.AssertDone();
            }
        }

        [Test]
        public async Task CachedInstructionAvoidsAnotherDownloadButStillRequiresPrivateDrivePermissions()
        {
            const string pdf = "%PDF-1.7\n%%EOF";
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/instruction", PrivateFile("instruction"));
            http.Expect("GET", "/files/instruction/permissions", Permissions(Owner));
            http.Expect("GET", "/files/instruction", pdf, query: "alt=media");
            http.Expect("GET", "/files/instruction", PrivateFile("instruction"));
            http.Expect("GET", "/files/instruction/permissions", Permissions(Owner));
            http.Expect("GET", "/files/instruction", PrivateFile("instruction"));
            http.Expect("GET", "/files/instruction/permissions", Permissions(Owner, LinkWriter));

            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                using (var first = new StreamReader(await provider.OpenInstructionPdfAsync("instruction")))
                using (var second = new StreamReader(await provider.OpenInstructionPdfAsync("instruction")))
                {
                    Assert.That(await first.ReadToEndAsync(), Is.EqualTo(pdf));
                    Assert.That(await second.ReadToEndAsync(), Is.EqualTo(pdf));
                }
                Assert.ThrowsAsync<InvalidOperationException>(() => provider.OpenInstructionPdfAsync("instruction"));
                http.AssertDone();
            }
        }

        [Test]
        public void InstructionExportSizeLimitSuggestsManualPdfAndDeletesTemporaryOfficeFile()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/folder", PrivateFile("folder", "folder"));
            http.Expect("GET", "/files/folder/permissions", Permissions(Owner));
            http.Expect("POST", "/upload/drive/v3/files", "", query: "uploadType=resumable",
                location: "https://www.googleapis.com/instruction-upload");
            http.Expect("PUT", "/instruction-upload", PrivateFile("temporary"));
            http.Expect("GET", "/files/temporary/permissions", Permissions(Owner));
            http.Expect("GET", "/files/temporary/export",
                @"{""error"":{""code"":403,""message"":""Too large"",""errors"":[{""reason"":""exportSizeLimitExceeded""}]}}",
                query: "application%2Fpdf", status: HttpStatusCode.Forbidden);
            http.Expect("GET", "/files/temporary", PrivateFile("temporary"));
            http.Expect("GET", "/files/temporary/permissions", Permissions(Owner));
            http.Expect("DELETE", "/files/temporary", null);

            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                var error = Assert.ThrowsAsync<PracticeInstructionExportTooLargeException>(() => provider.SaveInstructionPdfAsync(
                    "folder", "De.pdf", new byte[] { 1 }, "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                    "application/vnd.google-apps.document"));
                Assert.That(error.Message, Does.Contain("10 MB").And.Contain("lưu tệp Office thành PDF"));
                http.AssertDone();
            }
        }

        [TestCase(WorkspaceAppType.GoogleDocs, CloudNativeDocType.Document, "docx", "word/document.xml", "wordprocessingml.document", "document", "[p17] ")]
        [TestCase(WorkspaceAppType.GoogleSheets, CloudNativeDocType.Spreadsheet, "xlsx", "xl/workbook.xml", "spreadsheetml.sheet", "spreadsheet", "[q18] ")]
        [TestCase(WorkspaceAppType.GoogleSlides, CloudNativeDocType.Presentation, "pptx", "ppt/presentation.xml", "presentationml.presentation", "presentation", "[q19] ")]
        public async Task StarterUploadIsAValidPrivateNativeFileThatStudentsCopy(WorkspaceAppType app, CloudNativeDocType docType,
            string extension, string part, string packageType, string nativeType, string prefix)
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/folder", PrivateFile("folder", "folder"));
            http.Expect("GET", "/files/folder/permissions", Permissions(Owner));
            http.Expect("POST", "/upload/drive/v3/files", "", query: "uploadType=resumable",
                verifyBody: body => Assert.That(body, Does.Contain(prefix + "Mau").And.Contain("application/vnd.google-apps." + nativeType)
                    .And.Contain("folder")),
                location: "https://www.googleapis.com/template-upload");
            http.Expect("PUT", "/template-upload", PrivateFile("template", nativeType));
            http.Expect("GET", "/files/template/permissions", Permissions(Owner));
            http.Expect("GET", "/files/template", PrivateFile("template", nativeType));
            http.Expect("GET", "/files/template/permissions", Permissions(Owner));
            http.Expect("POST", "/files/template/copy", PrivateFile("workspace", nativeType));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner));
            ExpectLinkWriterGrant(http);

            using (var drive = NewDrive(http))
            using (var office = PracticeInstructionFileTests.OfficePackage(part, packageType))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                var upload = PracticeTemplateFiles.Read(app, "Mau." + extension, office);
                string id = await PracticeTemplateFiles.SaveAsync(provider, "folder", prefix, upload);
                Assert.That(id, Is.EqualTo("template"));
                var result = await provider.CreatePracticeFileAsync(id, "Submission", docType, null);
                Assert.That(result.File.CloudFileId, Is.EqualTo("workspace"));
                http.AssertDone();
            }
        }

        [Test]
        public void OriginalPreviewDoesNotExportAnUnlockedLinkSharedFile()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions",
                Permissions(Owner, @"{""id"":""anyoneWithLink"",""type"":""anyone"",""role"":""writer""}"));
            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.ThrowsAsync<InvalidOperationException>(() => provider.ExportLockedPracticeAsync(
                    "workspace", "u:link:", PracticeOriginalPreview.HtmlArchiveMimeType));
                http.AssertDone();
            }
        }

        [Test]
        public void OriginalHtmlPreviewRetainsSafeContentAndInlinesOnlyLocalRasterImages()
        {
            const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAACklEQVR42mMAAQAABQABDQottAAAAABJRU5ErkJggg==";
            using (var archive = MakeOriginalArchive(
                ("pages/first.html", Encoding.UTF8.GetBytes(
                    "<html><head><meta http-equiv=refresh content='0;url=https://example.test'>" +
                    "<style>@import 'https://example.test';</style></head><body><h1 onclick='evil()'>Bài tập</h1>" +
                    "<script>evil()</script><a href='https://example.test'>Link text</a><svg><script>evil()</script></svg>" +
                    "<table><tr><td colspan='2'>A &amp; B</td></tr></table>" +
                    "<img src='../images/one.png' onerror='evil()'><img src='//example.test/1.png' srcset='https://example.test'>" +
                    "<img src='../images/not-an-image.png'><iframe src='https://example.test'></iframe></body></html>")),
                ("images/one.png", Convert.FromBase64String(png)),
                ("images/not-an-image.png", Encoding.UTF8.GetBytes("<svg/>"))))
            {
                string html = PracticeOriginalPreview.RenderArchive(archive);
                Assert.That(html, Does.Contain("http-equiv=\"Content-Security-Policy\" content=\"" +
                    PracticeOriginalPreview.ContentPolicy + "\""));
                Assert.That(HttpUtility.HtmlDecode(html), Does.Contain("<h1>Bài tập</h1>"));
                Assert.That(html, Does.Contain("Link text")
                    .And.Contain("<td colspan=\"2\">A &amp; B</td>").And.Contain("data:image/png;base64," + png));
                Assert.That(html, Does.Not.Contain("example.test").And.Not.Contain("evil()")
                    .And.Not.Contain("<script").And.Not.Contain("<svg").And.Not.Contain("<iframe"));
                Assert.That(html.Split(new[] { "<img" }, StringSplitOptions.None).Length, Is.EqualTo(2));
            }
        }

        [Test]
        public void OriginalHtmlPreviewMatchesZipNamesWithWindowsInvalidPathCharacters()
        {
            const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAACklEQVR42mMAAQAABQABDQottAAAAABJRU5ErkJggg==";
            using (var archive = MakeOriginalArchive(
                ("sheets\\A _ B_ C_.html", Encoding.UTF8.GetBytes(
                    "<table><tr><td>First sheet</td></tr></table>" +
                    "<img src='../images/%C4%91%25%20%7C%20a%3Ab%3F.png'>")),
                ("sheets/second.htm", Encoding.UTF8.GetBytes("<p>Second sheet</p>")),
                ("images\\đ% _ a_b_.png", Convert.FromBase64String(png))))
            {
                byte[] bytes = archive.ToArray();
                PatchZipEntryName(bytes, "sheets\\A _ B_ C_.html", "sheets\\A | B: C?.html");
                PatchZipEntryName(bytes, "images\\đ% _ a_b_.png", "images\\đ% | a:b?.png");
                using (var raw = new MemoryStream(bytes))
                {
                    string html = PracticeOriginalPreview.RenderArchive(raw);
                    Assert.That(html, Does.Contain("<h2 class=\"sheet\">A _ B_ C_</h2>")
                        .And.Contain("<td>First sheet</td>").And.Contain("<p>Second sheet</p>")
                        .And.Contain("data:image/png;base64," + png));
                }
            }
        }

        [Test]
        public void OriginalHtmlPreviewRejectsInvalidLocalZipOffset()
        {
            using (var archive = MakeOriginalArchive(("sheet.html", Encoding.UTF8.GetBytes("<p>Sheet</p>"))))
            {
                byte[] bytes = archive.ToArray();
                int centralOffset = BitConverter.ToInt32(bytes, bytes.Length - 6);
                for (int i = 0; i < 4; i++)
                    bytes[centralOffset + 42 + i] = 0xff;
                using (var raw = new MemoryStream(bytes))
                    Assert.Throws<InvalidDataException>(() => PracticeOriginalPreview.RenderArchive(raw));
            }
        }

        [Test]
        public void OriginalHtmlPreviewRejectsOversizedInflatedMarkup()
        {
            using (var archive = MakeOriginalArchive(("sheet.html", new byte[3 * 1024 * 1024 + 1])))
            {
                Assert.Throws<InvalidDataException>(() => PracticeOriginalPreview.RenderArchive(archive));
            }
        }

        [Test]
        public async Task GrantPracticeViewerGrantsReaderOnlyForLockedOnTimeDocsSheetsAndSlides()
        {
            const string teacherEmail = "teacher@school.edu.vn";
            DateTime cutoff = DateTime.Now;
            DateTime expiresAtUtc = DateTime.UtcNow.AddHours(2);
            var cases = new[]
            {
                (WorkspaceAppType.GoogleDocs, "https://docs.google.com/document/d/workspace/view"),
                (WorkspaceAppType.GoogleSheets, "https://docs.google.com/spreadsheets/d/workspace/view"),
                (WorkspaceAppType.GoogleSlides, "https://docs.google.com/presentation/d/workspace/view")
            };

            foreach (var (appType, expectedUrl) in cases)
            {
                var http = new FakeDriveHandler();
                http.Expect("GET", "/files/workspace", PrivateModifiedFile("workspace", cutoff.AddMinutes(2)));
                http.Expect("GET", "/files/workspace/revisions", Revisions(Revision("owner", cutoff.AddMinutes(1), @"{""me"":true}")));
                http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student.Replace("writer", "reader")));
                http.Expect("POST", "/files/workspace/permissions", @"{""id"":""teacher-perm""}",
                    query: "sendNotificationEmail=false&fields=id",
                    verifyBody: body =>
                    {
                        Assert.That(body, Does.Contain(@"""type"":""user"""));
                        Assert.That(body, Does.Contain(@"""role"":""reader"""));
                        Assert.That(body, Does.Contain(teacherEmail));
                        Assert.That(body, Does.Contain(@"""expirationTime"":"));
                        Assert.That(body, Does.Not.Contain("writer"));
                    });

                using (var drive = NewDrive(http))
                {
                    var provider = new GoogleDriveStorageProvider(() => drive);
                    string permId = await provider.GrantPracticeViewerAsync("workspace", "u:student", teacherEmail, cutoff, expiresAtUtc);
                    Assert.That(permId, Is.EqualTo("teacher-perm"));
                    http.AssertDone();
                }

                Assert.That(PracticeGradingGrantService.BuildViewOnlyUrl(appType, "workspace"), Is.EqualTo(expectedUrl));
            }
        }

        [Test]
        public void GrantPracticeViewerRefusesUnlockedStudentFile()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateModifiedFile("workspace", DateTime.Now.AddMinutes(-1)));
            http.Expect("GET", "/files/workspace/revisions", Revisions());
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student));

            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                var ex = Assert.ThrowsAsync<InvalidOperationException>(() =>
                    provider.GrantPracticeViewerAsync("workspace", "u:student", "teacher@school.edu.vn", DateTime.Now));
                Assert.That(ex.Message, Does.Contain("quyền chỉ xem"));
                http.AssertDone();
            }
        }

        [Test]
        public void GrantPracticeViewerRefusesLateModifiedFile()
        {
            DateTime cutoff = DateTime.Now.AddMinutes(-10);
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateModifiedFile("workspace", cutoff.AddMinutes(5)));
            http.Expect("GET", "/files/workspace/revisions",
                Revisions(Revision("late", cutoff.AddMinutes(5), @"{""emailAddress"":""student@example.edu"",""displayName"":""Học sinh thử""}")));

            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                var ex = Assert.ThrowsAsync<InvalidOperationException>(() =>
                    provider.GrantPracticeViewerAsync("workspace", "u:student", "teacher@school.edu.vn", cutoff));
                Assert.That(ex.Message, Does.Contain("Học sinh thử").And.Contain("sau giờ nộp"));
                http.AssertDone();
            }
        }

        [Test]
        public void GrantPracticeViewerRefusesPubliclySharedOrUnownedFile()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateModifiedFile("workspace", DateTime.Now.AddMinutes(-1)));
            http.Expect("GET", "/files/workspace/revisions", Revisions());
            http.Expect("GET", "/files/workspace/permissions",
                Permissions(Owner, Student.Replace("writer", "reader"), @"{""id"":""pub"",""type"":""anyone"",""role"":""reader""}"));

            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.ThrowsAsync<InvalidOperationException>(() =>
                    provider.GrantPracticeViewerAsync("workspace", "u:student", "teacher@school.edu.vn", DateTime.Now));
                http.AssertDone();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task RevisionVerificationChecksEveryPageAndIgnoresOnlyOwnerEdits(bool lateStudentEdit)
        {
            DateTime cutoff = DateTime.Now.AddMinutes(-10);
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateModifiedFile("workspace", cutoff.AddMinutes(5)));
            http.Expect("GET", "/files/workspace/revisions",
                @"{""nextPageToken"":""next"",""revisions"":[" +
                Revision("owner", cutoff.AddMinutes(2), @"{""emailAddress"":""OWNER@example.edu""}") + "]}");
            DateTime lateAt = cutoff.AddMinutes(1);
            http.Expect("GET", "/files/workspace/revisions", lateStudentEdit
                ? Revisions(Revision("student", lateAt, @"{""emailAddress"":""student@example.edu""}"))
                : Revisions(Revision("on-time", cutoff.AddMinutes(-1))), query: "pageToken=next");

            using (var drive = NewDrive(http))
            {
                var result = await new GoogleDriveStorageProvider(() => drive).VerifyPracticeFileAsync("workspace", cutoff);
                if (lateStudentEdit)
                    Assert.That(result.Error, Does.Contain(StudentEmail).And.Contain(lateAt.ToString("HH:mm:ss")).And.Contain("sau giờ nộp"));
                else
                {
                    Assert.That(result.Error, Is.Null);
                    Assert.That(result.RevisionId, Is.EqualTo("owner"));
                }
            }
            http.AssertDone();
        }

        [TestCase(true, false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        public async Task RecheckKeepsGradePendingWhenRevisionEvidenceIsUnavailable(bool apiError, bool lateFile)
        {
            DateTime submitted = DateTime.Now.AddMinutes(-10);
            DateTime modified = submitted.AddMinutes(lateFile ? 5 : -1);
            var http = new FakeDriveHandler();
            ExpectRoleUpdate(http, "reader");
            http.Expect("GET", "/files/workspace", PrivateModifiedFile("workspace", modified));
            http.Expect("GET", "/files/workspace/revisions", apiError ? "{}" : Revisions(),
                status: apiError ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
            var artifact = ExamArtifact();

            using (var drive = NewDrive(http))
                Assert.That(await ExamPracticeService.RecheckDriveArtifactAsync(
                    new GoogleDriveStorageProvider(() => drive), artifact, submitted, DateTime.Now.AddMinutes(10)), Is.False);

            Assert.That(artifact.DriveVerifiedAtUtc, Is.Null);
            Assert.That(artifact.CaptureError, Does.Contain(lateFile ? "sau giờ nộp" : "lịch sử chỉnh sửa"));
            Assert.That(ExamWorkflowService.ArtifactSummary.Compile()(artifact).BlocksGrading, Is.True);
            http.AssertDone();
        }

        [Test]
        public async Task GrantPracticeViewerReusesExistingTeacherReaderPermission()
        {
            const string teacherEmail = "teacher@school.edu.vn";
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateModifiedFile("workspace", DateTime.Now.AddMinutes(-1)));
            http.Expect("GET", "/files/workspace/revisions", Revisions());
            http.Expect("GET", "/files/workspace/permissions",
                Permissions(Owner, Student.Replace("writer", "reader"),
                    @"{""id"":""existing-teacher"",""type"":""user"",""role"":""reader"",""emailAddress"":""" + teacherEmail + @"""}"));

            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                string permId = await provider.GrantPracticeViewerAsync("workspace", "u:student", teacherEmail, DateTime.Now);
                Assert.That(permId, Is.EqualTo("existing-teacher"));
                http.AssertDone();
            }
        }

        [Test]
        public async Task RevokePracticeViewerDeletesPermissionAndIgnoresNotFound()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace/permissions",
                Permissions(Owner, @"{""id"":""teacher-perm"",""type"":""user"",""role"":""reader""}"));
            http.Expect("DELETE", "/files/workspace/permissions/teacher-perm", "");
            http.Expect("GET", "/files/workspace/permissions",
                Permissions(Owner, @"{""id"":""gone-perm"",""type"":""user"",""role"":""reader""}"));
            http.Expect("DELETE", "/files/workspace/permissions/gone-perm", @"{""error"":{""code"":404,""message"":""Not Found""}}",
                status: HttpStatusCode.NotFound);
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner,
                @"{""id"":""folder-teacher"",""type"":""user"",""role"":""reader"",""permissionDetails"":[{""inherited"":true,""role"":""reader""}]}"));

            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                await provider.RevokePracticeViewerAsync("workspace", "teacher-perm");
                await provider.RevokePracticeViewerAsync("workspace", "gone-perm");
                await provider.RevokePracticeViewerAsync("workspace", "folder-teacher");
                http.AssertDone();
            }
        }

        [Test]
        public async Task RevokeGrantsKeepsPendingOnFailureAndCompletesOnRetry()
        {
            var grant = new PracticeGradingGrant
            {
                TeacherUserId = 10,
                TeacherGoogleEmail = "teacher@school.edu.vn",
                CloudFileId = "workspace",
                DrivePermissionId = "teacher-perm",
                GrantedAtUtc = DateTime.UtcNow.AddMinutes(-5),
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(55)
            };
            var list = new List<PracticeGradingGrant> { grant };

            var failHttp = new FakeDriveHandler();
            const string teacher = @"{""id"":""teacher-perm"",""type"":""user"",""role"":""reader""}";
            failHttp.Expect("GET", "/files/workspace/permissions", Permissions(Owner, teacher));
            failHttp.Expect("DELETE", "/files/workspace/permissions/teacher-perm",
                @"{""error"":{""code"":403,""message"":""Forbidden""}}",
                status: HttpStatusCode.Forbidden);
            using (var drive = NewDrive(failHttp))
            {
                int revoked = await PracticeGradingGrantService.RevokeGrantsAsync(
                    new GoogleDriveStorageProvider(() => drive), list, "teacher_reassigned", DateTime.UtcNow);
                Assert.That(revoked, Is.EqualTo(0));
                Assert.That(grant.RevocationRequestedAtUtc, Is.Not.Null);
                Assert.That(grant.RevokedAtUtc, Is.Null);
                Assert.That(grant.RevocationReason, Is.EqualTo("teacher_reassigned"));
                failHttp.AssertDone();
            }

            var retryHttp = new FakeDriveHandler();
            retryHttp.Expect("GET", "/files/workspace/permissions", Permissions(Owner, teacher));
            retryHttp.Expect("DELETE", "/files/workspace/permissions/teacher-perm", "");
            using (var drive = NewDrive(retryHttp))
            {
                int revoked = await PracticeGradingGrantService.RevokeGrantsAsync(
                    new GoogleDriveStorageProvider(() => drive), list, "expired", DateTime.UtcNow);
                Assert.That(revoked, Is.EqualTo(1));
                Assert.That(grant.RevokedAtUtc, Is.Not.Null);
                Assert.That(grant.RevocationReason, Is.EqualTo("teacher_reassigned"));
                retryHttp.AssertDone();
            }
        }

        [Test]
        public void ReopenStudentFileRefusesWhenTeacherReaderGrantExists()
        {
            var http = new FakeDriveHandler();
            http.Expect("GET", "/files/workspace", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions",
                Permissions(Owner, Student.Replace("writer", "reader"),
                    @"{""id"":""teacher-perm"",""type"":""user"",""role"":""reader"",""emailAddress"":""teacher@school.edu.vn""}"));

            using (var drive = NewDrive(http))
            {
                var provider = new GoogleDriveStorageProvider(() => drive);
                Assert.ThrowsAsync<InvalidOperationException>(() =>
                    provider.SetPracticeFileEditableAsync("workspace", "u:student", true, StudentEmail));
                http.AssertDone();
            }
        }

        [Test]
        public void HistoricalPdfSnapshotDoesNotAllowGradingWithoutPrivateDrivePermission()
        {
            var historical = new ExamPracticeArtifact
            {
                AttemptId = 5,
                QuestionId = 9,
                SchoolId = 1,
                StudentId = 3,
                AppType = WorkspaceAppType.GoogleSlides,
                CloudFileId = "legacy-file",
                PermissionId = null,
                Content = new byte[] { 1, 2, 3 },
                ContentType = "application/pdf",
                CapturedAt = DateTime.Now
            };

            var summary = ExamWorkflowService.ArtifactSummary.Compile()(historical);
            Assert.That(summary.HasDriveFile, Is.True);
            Assert.That(summary.HasPrivateDriveFile, Is.False);
            Assert.That(summary.OriginalViewUrl, Is.Null);
            Assert.That(summary.HasPdfSnapshot, Is.True);
            Assert.That(summary.IsVerifiedOnTime, Is.False);
            Assert.That(summary.BlocksGrading, Is.True);
            Assert.That(PracticeStorageSettings.ParseBool(null), Is.False);
            Assert.That(PracticeStorageSettings.ParseBool("true"), Is.True);
            Assert.That(PracticeStorageSettings.ParseGradingGrantMinutes(null), Is.EqualTo(120));
            Assert.That(PracticeStorageSettings.ParseGradingGrantMinutes("2"), Is.EqualTo(120));
            Assert.That(PracticeStorageSettings.ParseGradingGrantMinutes("999"), Is.EqualTo(120));
            Assert.That(PracticeStorageSettings.ParseGradingGrantMinutes("45"), Is.EqualTo(45));
        }

        [Test]
        public void PracticeGradingGrantGuardsRequireSubmittedLockedPrivateArtifactAndTeacherRole()
        {
            Assert.That(PracticeGradingGrantService.IsPrivatePermission("u:student"), Is.True);
            Assert.That(PracticeGradingGrantService.IsPrivatePermission("u:"), Is.False);
            Assert.That(PracticeGradingGrantService.IsPrivatePermission("legacy"), Is.False);
            Assert.That(PracticeGradingGrantService.IsPrivatePermission(null), Is.False);

            Assert.That(PracticeGradingGrantService.IsSubmittedAndLockedPractice(new StudentPractice
            {
                Status = PracticeStatus.Submitted,
                AccessMode = WorkspaceAccessMode.AnyoneViewOnly,
                ClosedOrSubmittedAt = DateTime.Now
            }), Is.True);
            Assert.That(PracticeGradingGrantService.IsSubmittedAndLockedPractice(new StudentPractice
            {
                Status = PracticeStatus.InProgress,
                AccessMode = WorkspaceAccessMode.AnyoneViewOnly,
                ClosedOrSubmittedAt = DateTime.Now
            }), Is.False);
            Assert.That(PracticeGradingGrantService.IsSubmittedAndLockedPractice(new StudentPractice
            {
                Status = PracticeStatus.Submitted,
                AccessMode = WorkspaceAccessMode.AnyoneCanEdit,
                ClosedOrSubmittedAt = DateTime.Now
            }), Is.False);
            Assert.That(PracticeGradingGrantService.IsSubmittedAndLockedPractice(new StudentPractice
            {
                Status = PracticeStatus.Submitted,
                AccessMode = WorkspaceAccessMode.AnyoneViewOnly,
                ClosedOrSubmittedAt = null
            }), Is.False);

            Assert.Throws<NotSupportedException>(() =>
                PracticeGradingGrantService.BuildViewOnlyUrl(WorkspaceAppType.DrawIO, "file-1"));

            Assert.That(ExamWorkflowService.CanGradePractice(new itexam_v2.Common.Models.UserSessionModel { Role = UserRole.Teacher, SchoolId = 1 }), Is.True);
            Assert.That(ExamWorkflowService.CanGradePractice(new itexam_v2.Common.Models.UserSessionModel { Role = UserRole.Teacher, SchoolId = null }), Is.False);
            Assert.That(ExamWorkflowService.CanGradePractice(new itexam_v2.Common.Models.UserSessionModel { Role = UserRole.Admin, SchoolId = 1 }), Is.False);
            Assert.That(ExamWorkflowService.CanGradePractice(new itexam_v2.Common.Models.UserSessionModel { Role = UserRole.Student, SchoolId = 1 }), Is.False);
        }

        [TestCase(AuthProviderType.Local)]
        [TestCase(AuthProviderType.Google)]
        public void LinkedTeacherCanSelectStoredEmailWithoutGoogleVerificationInItExam(AuthProviderType authProvider)
        {
            var teacher = new UserSessionModel
            {
                UserId = 42,
                Role = UserRole.Teacher,
                SchoolId = 1,
                AuthProvider = authProvider,
                Email = "nak.gv.12345678@itexam.online"
            };
            var link = TeacherGoogleLink(2, "google-sub-42", "teacher.verified@gmail.com");

            var selected = PracticeGradingGrantService.SelectTeacherGoogleLink(teacher, new[] { link });

            Assert.That(selected?.ProviderEmail, Is.EqualTo("teacher.verified@gmail.com"));
        }

        [TestCase(AuthProviderType.Local)]
        [TestCase(AuthProviderType.Google)]
        public void TeacherLinkSelectionPrefersVerifiedSubjectAndOtherwiseUsesOldestUsableLink(AuthProviderType authProvider)
        {
            var teacher = new UserSessionModel { UserId = 42, Role = UserRole.Teacher, AuthProvider = authProvider };
            var oldest = TeacherGoogleLink(2, "google-sub-42", "teacher.verified@gmail.com");
            var newest = TeacherGoogleLink(3, "google-sub-42-alt", "teacher.alt@gmail.com");
            var unusable = TeacherGoogleLink(1, "google-sub-incomplete", "   ");
            var links = new[] { newest, unusable, oldest };

            Assert.That(PracticeGradingGrantService.SelectTeacherGoogleLink(teacher, links), Is.SameAs(oldest));

            AccountOrchestratorService.BindVerifiedGoogleSession(teacher, newest.ProviderKey, newest.ProviderEmail);
            Assert.That(PracticeGradingGrantService.SelectTeacherGoogleLink(teacher, links), Is.SameAs(newest));

            AccountOrchestratorService.BindVerifiedGoogleSession(teacher, "unlinked-subject", newest.ProviderEmail);
            Assert.That(PracticeGradingGrantService.SelectTeacherGoogleLink(teacher, links), Is.SameAs(oldest));
        }

        [Test]
        public void TeacherLinkSelectionRejectsUnlinkedTeacherAndUnusableOrForeignLinks()
        {
            var teacher = new UserSessionModel { UserId = 42, Role = UserRole.Teacher, AuthProvider = AuthProviderType.Local };
            var foreign = TeacherGoogleLink(1, "google-sub-99", "other@gmail.com");
            foreign.UserId = 99;
            var nonGoogle = TeacherGoogleLink(2, "local-key", "teacher.verified@gmail.com");
            nonGoogle.Provider = AuthProviderType.Local;

            Assert.That(PracticeGradingGrantService.SelectTeacherGoogleLink(teacher, new UserLogin[0]), Is.Null);
            Assert.That(PracticeGradingGrantService.SelectTeacherGoogleLink(teacher, new[]
            {
                foreign,
                nonGoogle,
                TeacherGoogleLink(3, "", "teacher.verified@gmail.com"),
                TeacherGoogleLink(4, "google-sub-42", null)
            }), Is.Null);

            teacher.Role = UserRole.Student;
            Assert.That(PracticeGradingGrantService.SelectTeacherGoogleLink(teacher, new[]
            {
                TeacherGoogleLink(5, "google-sub-42", "teacher.verified@gmail.com")
            }), Is.Null);
        }

        [Test]
        public void GrantRecheckDeniesAChangedLinkedRecipient()
        {
            var granted = TeacherGoogleLink(1, "google-sub-42", "teacher.verified@gmail.com");
            Assert.That(PracticeGradingGrantService.IsSameGoogleLink(granted,
                TeacherGoogleLink(1, "google-sub-42", " TEACHER.VERIFIED@gmail.com ")), Is.True);
            Assert.That(PracticeGradingGrantService.IsSameGoogleLink(granted,
                TeacherGoogleLink(1, "google-sub-42", "changed@gmail.com")), Is.False);
            Assert.That(PracticeGradingGrantService.IsSameGoogleLink(granted,
                TeacherGoogleLink(2, "google-sub-alt", "teacher.verified@gmail.com")), Is.False);
        }

        private static UserLogin TeacherGoogleLink(int id, string subject, string email) => new UserLogin
        {
            Id = id,
            UserId = 42,
            Provider = AuthProviderType.Google,
            ProviderKey = subject,
            ProviderEmail = email
        };

        [Test]
        public void TeacherFirstLoginGoogleLinkPromptTriggersOnceForUnlinkedTeacherOnly()
        {
            var newTeacher = new AppUser
            {
                Id = 42,
                Role = UserRole.Teacher,
                IsActive = true
            };

            // Newly created unlinked teacher sees the first-login prompt.
            Assert.That(AccountOrchestratorService.ShouldPromptTeacherGoogleLinkOnFirstLogin(newTeacher, hasGoogleLink: false), Is.True);

            // School admin editing the newly issued teacher account before first sign-in sets UpdatedAt,
            // but must still prompt on the teacher's first successful sign-in.
            newTeacher.UpdatedAt = new DateTime(2026, 11, 29, 9, 0, 0);
            Assert.That(AccountOrchestratorService.ShouldPromptTeacherGoogleLinkOnFirstLogin(newTeacher, hasGoogleLink: false), Is.True);

            // Imported teacher who activates their account preserves UpdatedAt audit timestamp and still sees the first-login prompt.
            string activationCode = itexam_v2.Helpers.Security.AccountActivation.GenerateCode();
            var importedTeacher = new AppUser
            {
                Id = 44,
                Role = UserRole.Teacher,
                IsActive = true,
                ActivationCodeHash = itexam_v2.Helpers.Security.AccountActivation.HashCode(activationCode)
            };
            Assert.That(itexam_v2.Helpers.Security.AccountActivation.TryActivate(importedTeacher, activationCode, "Teacher#12345"), Is.True);
            Assert.That(importedTeacher.UpdatedAt, Is.Not.Null);
            Assert.That(AccountOrchestratorService.ShouldPromptTeacherGoogleLinkOnFirstLogin(importedTeacher, hasGoogleLink: false), Is.True);

            // Established teacher (GoogleLinkPromptHandled marked by upgrade migration) is not retroactively prompted.
            var establishedTeacher = new AppUser
            {
                Id = 45,
                Role = UserRole.Teacher,
                IsActive = true,
                GoogleLinkPromptHandled = true
            };
            Assert.That(AccountOrchestratorService.ShouldPromptTeacherGoogleLinkOnFirstLogin(establishedTeacher, hasGoogleLink: false), Is.False);

            // Already linked teacher does not see the prompt.
            Assert.That(AccountOrchestratorService.ShouldPromptTeacherGoogleLinkOnFirstLogin(newTeacher, hasGoogleLink: true), Is.False);

            // Non-teacher roles do not see the teacher first-login prompt.
            var newStudent = new AppUser { Id = 43, Role = UserRole.Student, IsActive = true };
            Assert.That(AccountOrchestratorService.ShouldPromptTeacherGoogleLinkOnFirstLogin(newStudent, hasGoogleLink: false), Is.False);

            // Once first login starts a session, GoogleLinkPromptHandled is set and subsequent logins (even after logout) do not re-trigger.
            LoginDeviceGuardService.StartSession(newTeacher, new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc));
            Assert.That(newTeacher.GoogleLinkPromptHandled, Is.True);
            Assert.That(AccountOrchestratorService.ShouldPromptTeacherGoogleLinkOnFirstLogin(newTeacher, hasGoogleLink: false), Is.False);
            LoginDeviceGuardService.EndSession(newTeacher);
            Assert.That(AccountOrchestratorService.ShouldPromptTeacherGoogleLinkOnFirstLogin(newTeacher, hasGoogleLink: false), Is.False);
        }

        [Test]
        public void VerifyExistingOnlyRejectsDifferentUnlinkedGoogleAccountInsteadOfAddingNewSignInMethod()
        {
            var ownLink = new UserLogin { UserId = 42, Provider = AuthProviderType.Google, ProviderKey = "sub-42", ProviderEmail = "teacher@school.edu" };
            var otherLink = new UserLogin { UserId = 99, Provider = AuthProviderType.Google, ProviderKey = "sub-99", ProviderEmail = "other@school.edu" };

            string err;
            // Verify-only rejects a different, unlinked Google account (prevents silently adding a new sign-in method).
            Assert.That(AccountOrchestratorService.CanLinkOrVerifyGoogleIdentity(42, existingGoogleLink: null, verifyExistingOnly: true, out err), Is.False);
            Assert.That(err, Is.Not.Null.And.Not.Empty);

            // Verify-only succeeds when the selected Google account matches the teacher's existing link.
            Assert.That(AccountOrchestratorService.CanLinkOrVerifyGoogleIdentity(42, ownLink, verifyExistingOnly: true, out err), Is.True);
            Assert.That(err, Is.Null);

            // First-time linking (verifyExistingOnly = false) allows an unlinked Google account, but still rejects another user's link.
            Assert.That(AccountOrchestratorService.CanLinkOrVerifyGoogleIdentity(42, existingGoogleLink: null, verifyExistingOnly: false, out err), Is.True);
            Assert.That(AccountOrchestratorService.CanLinkOrVerifyGoogleIdentity(42, otherLink, verifyExistingOnly: false, out err), Is.False);
        }

        private static string PrivateModifiedFile(string id, DateTime local)
        {
            return @"{""id"":""" + id + @""",""mimeType"":""application/vnd.google-apps.document"",""ownedByMe"":true,""writersCanShare"":false,""modifiedTime"":""" +
                   DriveTime(local) + @""",""owners"":[{""emailAddress"":""owner@example.edu""}]}";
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

        private static string DriveTime(DateTime local)
        {
            return local.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string Revision(string id, DateTime local, string user = null)
        {
            return @"{""id"":""" + id + @""",""modifiedTime"":""" + DriveTime(local) + @"""" +
                (user == null ? "" : @",""lastModifyingUser"":" + user) + "}";
        }

        private static string Revisions(params string[] revisions)
        {
            return @"{""revisions"":[" + string.Join(",", revisions) + "]}";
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
            if (role == "reader")
                http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student.Replace("writer", "reader")));
        }

        private static void ExpectSubmittedExamPublish(FakeDriveHandler http)
        {
            http.Expect("GET", "/files/workspace", PrivateFile("workspace"));
            http.Expect("GET", "/files/workspace/permissions", Permissions(Owner, Student.Replace("writer", "reader")));
            http.Expect("PATCH", "/files/workspace", @"{""id"":""workspace""}");
            http.Expect("POST", "/files/workspace/permissions", @"{""id"":""anyoneWithLink""}", verifyBody: AssertLinkReaderBody);
            ExpectSubmittedReadback(http, "workspace", OwnerLocked(PrivateFile("workspace")),
                Owner, Student.Replace("writer", "reader"), UnlistedReader);
        }

        private static MemoryStream MakeOriginalArchive(params (string Path, byte[] Body)[] entries)
        {
            var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var entry in entries)
                {
                    using (var writer = archive.CreateEntry(entry.Path).Open())
                    {
                        writer.Write(entry.Body, 0, entry.Body.Length);
                    }
                }
            }
            stream.Position = 0;
            return stream;
        }

        private static void PatchZipEntryName(byte[] archive, string safe, string invalid)
        {
            byte[] from = Encoding.UTF8.GetBytes(safe);
            byte[] to = Encoding.UTF8.GetBytes(invalid);
            Assert.That(to.Length, Is.EqualTo(from.Length));
            int patched = 0;
            for (int offset = 0; offset <= archive.Length - from.Length; offset++)
            {
                if (!from.SequenceEqual(archive.Skip(offset).Take(from.Length)))
                    continue;
                Buffer.BlockCopy(to, 0, archive, offset, to.Length);
                patched++;
                offset += from.Length - 1;
            }
            Assert.That(patched, Is.EqualTo(2));
        }

        private static PracticeController NewOriginalController(OriginalPracticeGrants grants, GoogleDriveStorageProvider storage = null)
        {
            var controller = new PracticeController(new OriginalPracticeSession(), grants, storage);
            var context = new OriginalPracticeHttpContext();
            var request = new RequestContext(context, new RouteData());
            controller.ControllerContext = new ControllerContext(request, controller);
            var routes = new RouteCollection();
            routes.MapRoute("Default", "{controller}/{action}/{id}", new { id = UrlParameter.Optional });
            controller.Url = new UrlHelper(request, routes);
            return controller;
        }

        private sealed class PracticeClassScope : IAccessScopeService
        {
            public Task<List<int>> GetAccessibleClassIdsAsync(UserSessionModel user, bool includeArchivedClasses, int? subjectId = null) =>
                throw new NotSupportedException();
            public Task<bool> CanAccessClassAsync(UserSessionModel user, int classId, bool includeArchivedClasses, int? subjectId = null) =>
                Task.FromResult(classId == 7 && includeArchivedClasses);
            public Task<bool> CanAccessStudentAsync(UserSessionModel user, int studentId, bool includeArchivedClasses, int? subjectId = null)
            {
                Assert.That(studentId, Is.EqualTo(6));
                Assert.That(includeArchivedClasses, Is.True);
                return Task.FromResult(false);
            }
            public bool CanAccessTeachingMaterial(UserSessionModel user, int? schoolId, int subjectId) => throw new NotSupportedException();
            public bool CanModifyTeachingMaterial(UserSessionModel user, int? schoolId, int subjectId) => throw new NotSupportedException();
            public bool CanStudentAccessMaterial(UserSessionModel user, int? schoolId, GradeLevel grade, GradeLevel studentGrade) => throw new NotSupportedException();
            public int GetEffectiveTeacherSubjectId(UserSessionModel user) => throw new NotSupportedException();
            public List<int> GetTeachingSubjectIds(UserSessionModel user) => throw new NotSupportedException();
        }

        private sealed class OriginalPracticeSession : ISessionHelper
        {
            public UserSessionModel GetCurrentSession() => new UserSessionModel { Role = UserRole.Teacher, AuthProvider = AuthProviderType.Local };
            public void SetSession(UserSessionModel sessionModel) => throw new NotSupportedException();
            public void SetAuthCookie(UserSessionModel session) => throw new NotSupportedException();
            public void RenewAuthCookie(string username, TimeSpan minimumLifetime) => throw new NotSupportedException();
            public void ClearSession() => throw new NotSupportedException();
        }

        private sealed class OriginalPracticeHttpContext : HttpContextBase
        {
            private readonly HttpContextBase _context = new HttpContextWrapper(new HttpContext(
                new HttpRequest("", "http://localhost/Practice/OpenOriginalFile/0", ""), new HttpResponse(TextWriter.Null)));
            public override HttpResponseBase Response => _context.Response;
            public override HttpRequestBase Request => _context.Request;
            public override System.Collections.IDictionary Items => _context.Items;
        }

        private sealed class OriginalPracticeGrants : IPracticeGradingGrantService
        {
            internal model_Result<OriginalPracticeAccess> Access;
            internal int NamedGrants;

            internal OriginalPracticeGrants(WorkspaceAppType type)
            {
                Access = model_Result<OriginalPracticeAccess>.Success(new OriginalPracticeAccess
                {
                    HasGoogleLink = true,
                    Practice = new StudentPractice { Id = 0, AppType = type, CloudFileId = "workspace", PermissionId = "u:link:" }
                });
            }

            public Task<model_Result<OriginalPracticeAccess>> GetOriginalPracticeAsync(int practiceId, UserSessionModel currentUser)
            {
                Assert.That(practiceId, Is.Zero);
                Assert.That(currentUser.AuthProvider, Is.EqualTo(AuthProviderType.Local));
                return Task.FromResult(Access);
            }
            public Task<model_Result<PracticeGradingAccessResult>> GrantStudentPracticeAccessAsync(int practiceId, UserSessionModel currentUser)
            {
                NamedGrants++;
                return Task.FromResult(model_Result<PracticeGradingAccessResult>.Success(new PracticeGradingAccessResult
                {
                    ViewUrl = PracticeGradingGrantService.BuildViewOnlyUrl(Access.Data.Practice.AppType, Access.Data.Practice.CloudFileId)
                }));
            }
            public Task<model_Result<PracticeGradingAccessResult>> GrantExamArtifactAccessAsync(int attemptId, int questionId, UserSessionModel currentUser) => throw new NotSupportedException();
            public Task<model_Result<(ExamPracticeArtifact Artifact, DateTime Cutoff)>> GetOriginalExamArtifactAsync(int attemptId, int questionId, UserSessionModel currentUser) => throw new NotSupportedException();
            public Task RevokeForTeacherAsync(int teacherUserId, string reason) => throw new NotSupportedException();
            public Task RevokeForStudentAsync(int studentId, string reason) => throw new NotSupportedException();
            public Task RevokeForStudentsAsync(IEnumerable<int> studentIds, string reason) => throw new NotSupportedException();
            public Task RevokeForSchoolAsync(int schoolId, string reason) => throw new NotSupportedException();
            public Task RevokeForClassAsync(int classId, string reason) => throw new NotSupportedException();
            public Task RevokeExpiredGrantsAsync() => throw new NotSupportedException();
        }

        private static DriveService NewDrive(FakeDriveHandler handler)
        {
            return new DriveService(new BaseClientService.Initializer { HttpClientFactory = new FakeFactory(handler) });
        }

        private const string UnlistedReader = @"{""id"":""anyoneWithLink"",""type"":""anyone"",""role"":""reader"",""allowFileDiscovery"":false}";

        private static string OwnerLocked(string file) =>
            file.Substring(0, file.Length - 1) + @",""contentRestrictions"":[{""readOnly"":true,""ownerRestricted"":true}]}";

        private static void ExpectSubmittedReadback(FakeDriveHandler http, string id, string file, params string[] permissions)
        {
            http.Expect("GET", "/files/" + id, file);
            http.Expect("GET", "/files/" + id + "/permissions", Permissions(permissions));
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

            internal void Expect(string method, string path, string response, string query = null, Action<string> verifyBody = null,
                HttpStatusCode status = HttpStatusCode.OK, string location = null, RetryConditionHeaderValue retryAfter = null)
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
                    var result = response == null
                        ? new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new StringContent("") }
                        : new HttpResponseMessage(status) { Content = new StringContent(response) };
                    if (location != null) result.Headers.Location = new Uri(location);
                    if (retryAfter != null) result.Headers.RetryAfter = retryAfter;
                    return result;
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
