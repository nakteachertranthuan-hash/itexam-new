using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Mvc;
using System.Web.Security;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Lessons;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Lessons;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class InteractiveLessonTests
    {
        private const string Json = "[{\"id\":\"q1\",\"prompt\":\"Chọn đáp án đúng\",\"answer\":[\"x\",\"y\"]}]";
        private const string Manifest = "<script type='application/json' id='itexam-checkpoints'>" + Json + "</script>";
        private const string Head = "<!DOCTYPE html><html><head><style>p{color:blue}</style>";
        private const string Body = "</head><body><p>Bài học</p><script>document.body.dataset.ready='yes';</script></body></html>";

        [Test]
        public void ParsesAndRemovesOnlyTheManifestAndHashesTheServedHtml()
        {
            Assert.That(InteractiveLessonContent.TryParseHtml(Head + Manifest + Body, out var package, out var error), Is.True, error);
            Assert.That(package.Html, Is.EqualTo(Head + Body));
            var checkpoint = package.Checkpoints.Single();
            Assert.That(checkpoint.Key, Is.EqualTo("q1"));
            Assert.That(checkpoint.Prompt, Is.EqualTo("Chọn đáp án đúng"));
            Assert.That(checkpoint.AnswerJson, Is.EqualTo("[\"x\",\"y\"]"));
            var bytes = Encoding.UTF8.GetBytes(package.Html);
            Assert.That(package.SizeBytes, Is.EqualTo(bytes.Length));
            using (var sha = SHA256.Create())
                Assert.That(package.Sha256, Is.EqualTo(BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant()));
        }

        [TestCase("")]
        [TestCase(Manifest + Manifest)]
        [TestCase(Manifest + "<script type='application/json' id='itexam&#45;checkpoints'>" + Json + "</script>")]
        [TestCase("<script type='text/javascript' id='itexam-checkpoints'>" + Json + "</script>")]
        [TestCase("<script type='application/json' id='itexam-checkpoints'>not-json</script>")]
        [TestCase("<script type='application/json' id='itexam-checkpoints'>[]</script>")]
        [TestCase("<script type='application/json' id='itexam-checkpoints'>" + Json)]
        public void RefusesMissingDuplicateOrMalformedManifests(string manifest)
        {
            Assert.That(InteractiveLessonContent.TryParseHtml(Head + manifest + Body, out var package, out var error), Is.False);
            Assert.That(package, Is.Null);
            Assert.That(error, Is.Not.Empty);
        }

        [TestCase("[{\"id\":\"Q\",\"prompt\":\"P\",\"answer\":1},{\"id\":\"q\",\"prompt\":\"P\",\"answer\":2}]")]
        [TestCase("[{\"id\":\"q\",\"prompt\":\"P\",\"answer\":1,\"answer\":2}]")]
        [TestCase("[{\"id\":\"q\",\"prompt\":\"P\"}]")]
        [TestCase("[{\"id\":\"q\",\"prompt\":\"P\",\"answer\":{}}]")]
        public void RefusesInvalidCheckpointEdits(string json)
        {
            Assert.That(InteractiveLessonContent.TryParseCheckpoints(json, out var checkpoints, out _), Is.False);
            Assert.That(checkpoints, Is.Null);
        }

        [Test]
        public void EnforcesThreeMiBInUtf8EvenWhenTheDeclaredLengthIsSmaller()
        {
            var html = Head + Manifest + Body;
            int limit = InteractiveLessonContent.MaxBytes;
            byte[] exact = Encoding.UTF8.GetBytes(html + new string(' ', limit - Encoding.UTF8.GetByteCount(html)));
            using (var upload = new MemoryStream(exact))
                Assert.That(InteractiveLessonContent.TryReadUpload(upload, "BaiHoc.HTML", exact.Length, out _, out var error), Is.True, error);
            var over = exact.Concat(Encoding.UTF8.GetBytes("ế")).ToArray();
            using (var upload = new MemoryStream(over))
                Assert.That(InteractiveLessonContent.TryReadUpload(upload, "BaiHoc.html", limit, out _, out _), Is.False);
            Assert.That(InteractiveLessonContent.TryParseHtml(Encoding.UTF8.GetString(over), out _, out _), Is.False);
            using (var invalid = new MemoryStream(new byte[] { 0xff }))
                Assert.That(InteractiveLessonContent.TryReadUpload(invalid, "BaiHoc.html", 1, out _, out _), Is.False);
            using (var wrongType = new MemoryStream(exact))
                Assert.That(InteractiveLessonContent.TryReadUpload(wrongType, "BaiHoc.txt", exact.Length, out _, out _), Is.False);
        }

        [Test]
        public async Task SaveRefusesPublishingAnInteractiveLessonWithoutCheckpoints()
        {
            using (var db = new ItExamDbContext { TeacherClassAssignments = null })
            {
                var result = await new LessonService(db, new TeacherAuth()).SaveLessonByTeacherAsync(
                    new LessonUpsertViewModel { ContentType = LessonContentType.InteractiveHtml, IsPublished = true });
                Assert.That(result.IsSuccess, Is.False);
                Assert.That(result.Message, Is.EqualTo(InteractiveLessonContent.PublishError));
            }
            Assert.That(InteractiveLessonContent.CanPublish(LessonContentType.RichText, false), Is.True);
            Assert.That(InteractiveLessonContent.CanPublish(LessonContentType.InteractiveHtml, true), Is.True);
        }

        [Test]
        public void TeacherPackagesUseSchoolAndSubjectScope()
        {
            var teacher = new UserSessionModel { Role = UserRole.Teacher, UserId = 4, SchoolId = 1 };
            var student = new UserSessionModel { Role = UserRole.Student, UserId = 9, SchoolId = 1, Grade = GradeLevel.Grade6 };
            var lessons = new[]
            {
                new Lesson { Id = 0, SchoolId = 1, SubjectId = 2, Grade = GradeLevel.Grade6, ContentType = LessonContentType.InteractiveHtml },
                new Lesson { Id = 1, SchoolId = 2, SubjectId = 2, Grade = GradeLevel.Grade6, ContentType = LessonContentType.InteractiveHtml },
                new Lesson { Id = 2, SchoolId = 1, SubjectId = 3, Grade = GradeLevel.Grade6, ContentType = LessonContentType.InteractiveHtml },
                new Lesson { Id = 3, SchoolId = 1, SubjectId = 2, Grade = GradeLevel.Grade6 },
                new Lesson { Id = 4, SchoolId = 1, SubjectId = 3, Grade = GradeLevel.Grade6, CreatedByUserId = 4, ContentType = LessonContentType.InteractiveHtml }
            }.AsQueryable();
            var packages = lessons.Select(l => new LessonInteractivePackage { LessonId = l.Id }).ToList().AsQueryable();
            var subjects = new[] { 2 };
            Assert.That(LessonScope.InteractivePackagesForTeacher(packages, lessons, student, subjects, 0), Is.Empty);
            foreach (int id in new[] { 0, 4 })
                Assert.That(LessonScope.InteractivePackagesForTeacher(packages, lessons, teacher, subjects, id).Single().LessonId, Is.EqualTo(id));
            foreach (int id in new[] { 1, 2, 3 })
                Assert.That(LessonScope.InteractivePackagesForTeacher(packages, lessons, teacher, subjects, id), Is.Empty);
        }

        [TestCase(nameof(LessonController.PreviewInteractive), false)]
        [TestCase(nameof(LessonController.GetInteractiveCheckpoints), true)]
        public void PreviewAndAnswerEndpointsRequireVerifiedTeachers(string action, bool modifiesForm)
        {
            var method = typeof(LessonController).GetMethod(action);
            var auth = method.GetCustomAttribute<CustomAuthAttribute>();
            Assert.That(auth.VerifyWithDatabase, Is.True);
            var roles = typeof(CustomAuthAttribute).GetField("_allowedRoles", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(roles.GetValue(auth), Is.EqualTo(new[] { UserRole.Teacher }));
            if (modifiesForm)
            {
                Assert.That(method.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null);
                Assert.That(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);
            }
            else
            {
                Assert.That(method.GetCustomAttribute<HttpGetAttribute>(), Is.Not.Null);
            }
        }

        [Test]
        public void StudentListsPublishedInteractiveLessonsButFrameRequiresOpenLessonAndLatestVersion()
        {
            var student = new UserSessionModel { Role = UserRole.Student, UserId = 9, SchoolId = 1, Grade = GradeLevel.Grade6 };
            var lessons = new[]
            {
                InteractiveLesson(0),
                InteractiveLesson(1, locked: true),
                InteractiveLesson(2, published: false),
                InteractiveLesson(3, schoolId: 2),
                InteractiveLesson(4, grade: GradeLevel.Grade7),
                new Lesson { Id = 5, SchoolId = 1, Grade = GradeLevel.Grade6, IsPublished = true }
            }.AsQueryable();
            var packages = lessons.Select(l => new LessonInteractivePackage { LessonId = l.Id, Version = 1 })
                .ToList();
            packages.Add(new LessonInteractivePackage { LessonId = 0, Version = 2 });
            Assert.That(LessonScope.ForStudent(lessons, student).Select(l => l.Id), Is.EqualTo(new[] { 0, 1, 5 }));
            Assert.That(LessonScope.OpenForStudent(lessons, student).Select(l => l.Id), Is.EqualTo(new[] { 0, 5 }));
            var latest = LessonScope.InteractivePackagesForStudent(packages.AsQueryable(), lessons, student, 0);
            Assert.That(latest.Single().Version, Is.EqualTo(2));
            Assert.That(latest.Where(p => p.Version == 1), Is.Empty);
            foreach (var id in new[] { 1, 2, 3, 4, 5 })
                Assert.That(LessonScope.InteractivePackagesForStudent(packages.AsQueryable(), lessons, student, id), Is.Empty);
        }

        [Test]
        public void FrameEndpointRequiresVerifiedStudentOrTeacher()
        {
            var method = typeof(LessonController).GetMethod(nameof(LessonController.InteractiveFrame));
            var auth = method.GetCustomAttribute<CustomAuthAttribute>();
            Assert.That(auth.VerifyWithDatabase, Is.True);
            var roles = typeof(CustomAuthAttribute).GetField("_allowedRoles", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(roles.GetValue(auth), Is.EqualTo(new[] { UserRole.Student, UserRole.Teacher }));
            Assert.That(method.GetCustomAttribute<HttpGetAttribute>(), Is.Not.Null);
        }

        [Test]
        public void CheckpointDetailsMarkupIsCollapsedAndRendersVerifiedAndPendingStates()
        {
            var markup = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
                "..", "..", "..", "Views", "Lesson", "_InteractiveViewer.cshtml"));

            Assert.That(markup, Does.Contain("Model.Checkpoints != null && Model.Checkpoints.Count > 0"));
            Assert.That(markup, Does.Contain("Checkpoint cần đạt"));
            Assert.That(markup, Does.Contain("verified == total ? \"text-success\" : null"));
            Assert.That(markup, Does.Contain("aria-controls=\"interactive-checkpoint-details\" aria-expanded=\"false\">Xem chi tiết"));
            Assert.That(markup, Does.Contain("id=\"interactive-checkpoint-details\" class=\"list-unstyled small mb-0\" data-interactive-details hidden"));
            Assert.That(markup.IndexOf("data-interactive-details hidden", StringComparison.Ordinal),
                Is.GreaterThan(markup.IndexOf("data-interactive-progress", StringComparison.Ordinal)));
            Assert.That(markup, Does.Contain("checkpoint.Verified ? \"text-success\" : null"));
            Assert.That(markup, Does.Contain("data-checkpoint-pending hidden=\"@checkpoint.Verified\""));
            Assert.That(markup, Does.Contain("data-checkpoint-done hidden=\"@(!checkpoint.Verified)\""));
            Assert.That(markup, Does.Contain("data-checkpoint-retry hidden>Chưa đúng — hãy thử lại"));
            Assert.That(markup, Does.Not.Contain("Đã xác minh").And.Not.Contain("Chưa trả lời"));
        }

        [Test]
        public void FrameTokenIsShortLivedBoundToEveryIdAndTamperProof()
        {
            var signer = InteractiveLessonFrameToken.Current;
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            string token = signer.Issue(9, 0, 2, now);
            Assert.That(signer.IsValid(token, 9, 0, 2, now.AddMinutes(4)), Is.True);
            Assert.That(signer.IsValid(token, 9, 0, 2, now.AddMinutes(5)), Is.False);
            Assert.That(signer.IsValid(token, 8, 0, 2, now), Is.False);
            Assert.That(signer.IsValid(token, 9, 1, 2, now), Is.False);
            Assert.That(signer.IsValid(token, 9, 0, 3, now), Is.False);
            var data = System.Web.HttpServerUtility.UrlTokenDecode(token);
            data[data.Length - 1] ^= 1;
            Assert.That(signer.IsValid(System.Web.HttpServerUtility.UrlTokenEncode(data), 9, 0, 2, now), Is.False);
        }

        [Test]
        public void DefaultFrameTokenUsesPurposeScopedMachineKeyWithoutHostedConfiguration()
        {
            var signer = InteractiveLessonFrameToken.Current;
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            string token = signer.Issue(9, 0, 2, now);
            Assert.That(token, Does.Match("^[A-Za-z0-9_-]+$"));
            var encoded = System.Web.HttpServerUtility.UrlTokenDecode(token);
            var payload = MachineKey.Unprotect(encoded, "ITExam.InteractiveLessonFrame.v1");
            var wrongPurpose = MachineKey.Protect(payload, "OtherPurpose");
            Assert.That(signer.IsValid(System.Web.HttpServerUtility.UrlTokenEncode(wrongPurpose), 9, 0, 2, now), Is.False);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("0")]
        [TestCase("not-a-token!")]
        [TestCase("not+a-token0")]
        public void DefaultFrameTokenRejectsMissingAndMalformedInput(string token)
        {
            Assert.That(InteractiveLessonFrameToken.Current.IsValid(token, 9, 0, 2, DateTime.UtcNow), Is.False);
        }

        [Test]
        public void FrameTokenRejectsUnexpectedUnprotectedPayloadSize()
        {
            var signer = new InteractiveLessonFrameToken(payload => payload, payload => payload);
            string token = System.Web.HttpServerUtility.UrlTokenEncode(new byte[] { 1 });
            Assert.That(signer.IsValid(token, 9, 0, 2, DateTime.UtcNow), Is.False);
        }

        [TestCase("<!DOCTYPE html><!--intro--><html lang='vi'><head data-label='a>b'>")]
        [TestCase("<!DOCTYPE html><html>")]
        [TestCase("")]
        public void FrameBridgePrecedesLessonScriptsAndPreservesDocumentPreamble(string preamble)
        {
            const string lesson = "<script>ITExamLesson.finish();</script>";
            string result = InteractiveLessonContent.AddFrameBridge(preamble + lesson, "window.ITExamLesson = {};");
            Assert.That(result, Does.StartWith(preamble + "<script>\nwindow.ITExamLesson"));
            Assert.That(result, Does.EndWith(lesson));
        }

        [Test]
        public async Task CompleteLessonServiceRejectsOpenInteractiveLessonBeforeProgressAccess()
        {
            using (var db = new ItExamDbContext
            {
                Lessons = new InMemoryLessons(InteractiveLesson(0)),
                StudentLessons = null
            })
            {
                var result = await new LessonService(db, new StudentAuth()).MarkLessonCompletedAsync(0);
                Assert.That(result.IsSuccess, Is.False);
                Assert.That(result.Message, Is.EqualTo("Không thể đánh dấu hoàn thành thủ công cho bài học này."));
            }
        }

        [TestCase("\"  Xin Chào \"", "\"xin chào\"", false, true)]
        [TestCase("\"YES\"", "\"no\"", false, false)]
        [TestCase("1.50", "1.5", false, true)]
        [TestCase("1", "\"1\"", false, false)]
        [TestCase("true", "true", false, true)]
        [TestCase("[1,2]", "[2,1]", false, false)]
        [TestCase("[1,2,1]", "[2,1,1]", true, true)]
        [TestCase("[1,2,1]", "[2,2,1]", true, false)]
        [TestCase("[1,2]", "[[1],2]", false, false)]
        public void CheckpointAnswerComparisonIsNormalized(string expected, string submitted, bool ignoreOrder, bool correct)
        {
            Assert.That(InteractiveCheckpointService.Matches(
                new LessonInteractiveCheckpoint { AnswerJson = expected, IgnoreAnswerOrder = ignoreOrder }, submitted),
                Is.EqualTo(correct));
        }

        [Test]
        public void EditingCheckpointMetadataCannotAddRemoveOrRenameManifestKeys()
        {
            var keys = new[] { "q1", "q2" };
            bool Same(params string[] edits) => InteractiveLessonContent.HasSameCheckpointKeys(keys,
                edits.Select(key => new LessonInteractiveCheckpoint { Key = key }));
            Assert.That(Same("q2", "q1"), Is.True);
            Assert.That(Same("Q1", "q2"), Is.False);
            Assert.That(Same("q3", "q2"), Is.False);
            Assert.That(Same("q1"), Is.False);
            Assert.That(Same("q1", "q2", "q3"), Is.False);
        }

        [Test]
        public void ManifestAllowsUnorderedArraysOnlyWhenDeclared()
        {
            const string unordered = "[{\"id\":\"q1\",\"prompt\":\"P\",\"answer\":[1,2],\"ignoreOrder\":true}]";
            Assert.That(InteractiveLessonContent.TryParseCheckpoints(unordered, out var checkpoints, out _), Is.True);
            Assert.That(checkpoints.Single().IgnoreAnswerOrder, Is.True);
            Assert.That(InteractiveLessonContent.TryParseCheckpoints(unordered.Replace("[1,2]", "1"), out _, out _), Is.False);
            Assert.That(InteractiveLessonContent.TryParseCheckpoints(unordered.Replace("true", "1"), out _, out _), Is.False);
        }

        [Test]
        public void StaleOrOutOfScopeVersionsCannotBeSubmitted()
        {
            var student = new UserSessionModel { Role = UserRole.Student, UserId = 9, SchoolId = 1, Grade = GradeLevel.Grade6 };
            var lessons = new[] { InteractiveLesson(0), InteractiveLesson(1, schoolId: 2) }.AsQueryable();
            var packages = new[] { new LessonInteractivePackage { LessonId = 0, Version = 2 },
                new LessonInteractivePackage { LessonId = 1, Version = 1 } }.AsQueryable();
            int? Version(int lessonId) => LessonScope.InteractivePackagesForStudent(packages, lessons, student, lessonId)
                .Select(p => (int?)p.Version).SingleOrDefault();
            Assert.That(InteractiveCheckpointService.VersionError(Version(0), 1), Does.Contain("phiên bản mới"));
            Assert.That(InteractiveCheckpointService.VersionError(Version(1), 1), Does.Contain("chưa được mở"));
            Assert.That(InteractiveCheckpointService.VersionError(Version(0), 2), Is.Null);
        }

        [Test]
        public void OpeningWithoutAnswersDoesNotCompleteLesson()
        {
            var visit = LessonService.RecordLessonVisit(null, 0, 9, DateTime.Now);
            Assert.That(visit.Status, Is.EqualTo(LearningStatus.Learning));
            Assert.That(visit.CompletedAt, Is.Null);
            Assert.That(LessonService.RecordLessonVisit(visit, 0, 9, DateTime.Now).Status, Is.EqualTo(LearningStatus.Learning));
        }

        [Test]
        public void CompletionNeedsAllCurrentAnswersAndDuplicateCreditIsIdempotent()
        {
            var checkpoints = new[]
            {
                new LessonInteractiveCheckpoint { Id = 10, Key = "one", AnswerJson = "10" },
                new LessonInteractiveCheckpoint { Id = 11, Key = "two", AnswerJson = "11" }
            };
            var verified = new HashSet<int>();
            var request = new SubmitCheckpointRequest { CheckpointId = "one", AnswerJson = "0" };
            var result = InteractiveCheckpointService.Grade(checkpoints, verified, request, false, out var inserted);
            Assert.That(result.Data.Verified, Is.False);
            Assert.That(result.Data.Completed, Is.False);
            Assert.That(inserted, Is.Null);
            request.AnswerJson = "10";
            result = InteractiveCheckpointService.Grade(checkpoints, verified, request, false, out inserted);
            Assert.That(inserted, Is.EqualTo(10));
            Assert.That(result.Data.Completed, Is.False);
            result = InteractiveCheckpointService.Grade(checkpoints, verified, request, false, out inserted);
            Assert.That(inserted, Is.Null);
            Assert.That(result.Data.VerifiedCount, Is.EqualTo(1));
            request.AnswerJson = "0";
            result = InteractiveCheckpointService.Grade(checkpoints, verified, request, false, out inserted);
            Assert.That(result.Data.Verified, Is.False);
            Assert.That(result.Data.VerifiedCount, Is.EqualTo(1));
            Assert.That(verified, Does.Contain(10));
            Assert.That(inserted, Is.Null);
            request.CheckpointId = "two";
            request.AnswerJson = "11";
            result = InteractiveCheckpointService.Grade(checkpoints, verified, request, false, out inserted);
            Assert.That(inserted, Is.EqualTo(11));
            Assert.That(result.Data.Completed, Is.True);
            verified.Clear(); // New version has its own checkpoint IDs.
            request.AnswerJson = "0";
            Assert.That(InteractiveCheckpointService.Grade(checkpoints, verified, request, true, out inserted).Data.Completed, Is.True);
            Assert.That(InteractiveCheckpointService.Grade(checkpoints, verified, request, false, out inserted).Data.Completed, Is.False);
        }

        [Test]
        public void SubmissionRequiresStudentAntiForgeryAndEnforcesPerLessonMinuteLimit()
        {
            var method = typeof(LessonController).GetMethod(nameof(LessonController.SubmitCheckpoint));
            var auth = method.GetCustomAttribute<CustomAuthAttribute>();
            Assert.That(auth.VerifyWithDatabase, Is.True);
            var roles = typeof(CustomAuthAttribute).GetField("_allowedRoles", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(roles.GetValue(auth), Is.EqualTo(new[] { UserRole.Student }));
            Assert.That(method.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null);
            Assert.That(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);
            var now = DateTimeOffset.UtcNow;
            for (int i = 0; i < 20; i++)
                Assert.That(CheckpointRateLimit.Allow(42, 0, now), Is.True);
            Assert.That(CheckpointRateLimit.Allow(42, 0, now), Is.False);
            Assert.That(CheckpointRateLimit.Allow(42, 1, now), Is.True);
            Assert.That(CheckpointRateLimit.Allow(43, 0, now), Is.True);
            Assert.That(CheckpointRateLimit.Allow(42, 0, now.AddMinutes(1)), Is.True);
        }

        [TestCase("https://www.youtube.com/watch?v=dQw4w9WgXcQ&list=PL1")]
        [TestCase(" https://youtu.be/dQw4w9WgXcQ?si=abc ")]
        [TestCase("https://m.youtube.com/shorts/dQw4w9WgXcQ")]
        [TestCase("https://www.youtube.com/embed/dQw4w9WgXcQ?start=42")]
        [TestCase("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ")]
        public void ParsesSupportedYouTubeUrls(string url)
        {
            Assert.That(VideoLessonContent.TryGetVideoId(url, out string id), Is.True);
            Assert.That(id, Is.EqualTo("dQw4w9WgXcQ"));
        }

        [TestCase("https://youtube.com.example.org/watch?v=dQw4w9WgXcQ")]
        [TestCase("https://evil.example@www.youtube.com/watch?v=dQw4w9WgXcQ")]
        [TestCase("https://youtube.com/watch?v=dQw4w9WgXcQ&v=otherAnswer")]
        [TestCase("https://youtu.be/dQw4w9WgXcQQ")]
        [TestCase("https://youtu.be/dQw4w9WgXcQ/another")]
        [TestCase("ftp://www.youtube.com/watch?v=dQw4w9WgXcQ")]
        public void RejectsUnsupportedOrAmbiguousYouTubeUrls(string url)
        {
            Assert.That(VideoLessonContent.TryGetVideoId(url, out _), Is.False);
        }

        [Test]
        public void VideoPackageKeepsVersionedQuestionsOrderedWithServerOnlyAnswer()
        {
            const string questions = "[{\"time\":\"01:05\",\"prompt\":\"Q2\",\"options\":[\"A\",\"B\"],\"correct\":1}," +
                "{\"time\":\"00:03\",\"prompt\":\"Q1\",\"options\":[\"A\",\"B\"],\"correct\":0}]";
            const string video = "https://youtu.be/dQw4w9WgXcQ";
            Assert.That(VideoLessonContent.TryCreatePackage(video, questions, out var package, out var error), Is.True, error);
            Assert.That(package.Checkpoints.Select(q => q.VideoTimeSeconds), Is.EqualTo(new[] { 3, 65 }));
            Assert.That(package.Checkpoints.Last().AnswerJson, Is.EqualTo("1"));
            Assert.That(package.Checkpoints.Last().VideoOptionsJson, Is.EqualTo("[\"A\",\"B\"]"));
            Assert.That(VideoLessonContent.TryCreatePackage(video, questions.Replace("01:05", "00:03"), out _, out _), Is.False);
            Assert.That(VideoLessonContent.TryCreatePackage(video, questions.Replace("01:05", "00:60"), out _, out _), Is.False);
        }

        [Test]
        public void VideoStudyAllowsSameOriginPracticePdfWithoutOpeningTheHtmlSandbox()
        {
            string frames = VideoLessonContent.StudyPolicy.Split(';').Select(item => item.Trim())
                .Single(item => item.StartsWith("frame-src "));
            Assert.That(frames.Split(' ').Skip(1),
                Is.EquivalentTo(new[] { "'self'", "https://www.youtube-nocookie.com", "https://www.youtube.com" }));
            Assert.That(InteractiveLessonContent.FramePolicy.Split(';').Select(item => item.Trim()),
                Does.Contain("frame-src 'none'"));
        }

        [Test]
        public void VideoScopeRequiresSchoolGradePublishAndUnlockedState()
        {
            var student = new UserSessionModel { Role = UserRole.Student, UserId = 9, SchoolId = 1, Grade = GradeLevel.Grade6 };
            var lessons = new[]
            {
                InteractiveLesson(0), InteractiveLesson(1, locked: true), InteractiveLesson(2, published: false),
                InteractiveLesson(3, schoolId: 2), InteractiveLesson(4, grade: GradeLevel.Grade7)
            };
            foreach (var lesson in lessons) lesson.ContentType = LessonContentType.Video;
            var query = lessons.AsQueryable();
            var packages = lessons.Select(l => new LessonInteractivePackage { LessonId = l.Id, Version = 1 }).AsQueryable();
            Assert.That(LessonScope.ForStudent(query, student).Select(l => l.Id), Is.EqualTo(new[] { 0, 1 }));
            Assert.That(LessonScope.ManuallyCompletableForStudent(query, student), Is.Empty);
            Assert.That(LessonScope.InteractivePackagesForStudent(packages, query, student, 0).Single().Version, Is.EqualTo(1));
            foreach (int id in new[] { 1, 2, 3, 4 })
                Assert.That(LessonScope.InteractivePackagesForStudent(packages, query, student, id), Is.Empty);
        }

        [Test]
        public void VideoEndRequiresAllCurrentCheckpointsAndAnswerAloneDoesNotComplete()
        {
            var checkpoints = new[] { new LessonInteractiveCheckpoint { Id = 9, Key = "video-2", AnswerJson = "0" } };
            var verified = new HashSet<int>();
            var answer = new SubmitCheckpointRequest { CheckpointId = "video-2", AnswerJson = "0" };
            var result = InteractiveCheckpointService.Grade(checkpoints, verified, answer, false, out var newlyVerified,
                canComplete: false);
            Assert.That(result.Data.Verified, Is.True);
            Assert.That(result.Data.Completed, Is.False);
            Assert.That(newlyVerified, Is.EqualTo(9));
            Assert.That(InteractiveCheckpointService.CanRecordVideoEnd(true, verified.Count, checkpoints.Length), Is.True);
            Assert.That(InteractiveCheckpointService.CanRecordVideoEnd(true, 0, 1), Is.False);
            Assert.That(InteractiveCheckpointService.CanRecordVideoEnd(true, 0, 0), Is.False);
            Assert.That(InteractiveCheckpointService.CanRecordVideoEnd(false, 1, 1), Is.False);
            Assert.That(InteractiveCheckpointService.Grade(checkpoints, verified, answer, true, out _, canComplete: false)
                .Data.Completed, Is.True);
            var endpoint = typeof(LessonController).GetMethod(nameof(LessonController.MarkVideoEnded));
            Assert.That(endpoint.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null);
            Assert.That(endpoint.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);
            Assert.That(endpoint.GetCustomAttribute<CustomAuthAttribute>().VerifyWithDatabase, Is.True);
        }

        private static Lesson InteractiveLesson(int id, bool locked = false, bool published = true,
            int schoolId = 1, GradeLevel grade = GradeLevel.Grade6)
        {
            return new Lesson { Id = id, SchoolId = schoolId, Grade = grade, IsPublished = published,
                IsLocked = locked, ContentType = LessonContentType.InteractiveHtml };
        }

        private sealed class StudentAuth : IAuthVerificationService
        {
            public Task<model_Result<UserSessionModel>> VerifyActiveSessionAsync(bool forceDbCheck = true, bool requireCompletedProfile = true)
            {
                return Task.FromResult(model_Result<UserSessionModel>.Success(
                    new UserSessionModel { Role = UserRole.Student, UserId = 9, SchoolId = 1, Grade = GradeLevel.Grade6 }));
            }
        }

        private sealed class InMemoryLessons : DbSet<Lesson>, IQueryable<Lesson>, IDbAsyncQueryProvider
        {
            private readonly IQueryable<Lesson> _lessons;

            internal InMemoryLessons(params Lesson[] lessons) { _lessons = lessons.AsQueryable(); }

            Type IQueryable.ElementType => typeof(Lesson);
            Expression IQueryable.Expression => _lessons.Expression;
            IQueryProvider IQueryable.Provider => this;
            IQueryable IQueryProvider.CreateQuery(Expression expression) => new InMemoryLessons(
                _lessons.Provider.CreateQuery<Lesson>(expression).ToArray());
            IQueryable<T> IQueryProvider.CreateQuery<T>(Expression expression) => (IQueryable<T>)((IQueryProvider)this).CreateQuery(expression);
            object IQueryProvider.Execute(Expression expression) => _lessons.Provider.Execute(expression);
            T IQueryProvider.Execute<T>(Expression expression) => _lessons.Provider.Execute<T>(expression);
            public Task<object> ExecuteAsync(Expression expression, CancellationToken cancellationToken) =>
                Task.FromResult(_lessons.Provider.Execute(expression));
            public Task<T> ExecuteAsync<T>(Expression expression, CancellationToken cancellationToken) =>
                Task.FromResult(_lessons.Provider.Execute<T>(expression));
        }

        private sealed class TeacherAuth : IAuthVerificationService
        {
            public Task<model_Result<UserSessionModel>> VerifyActiveSessionAsync(bool forceDbCheck = true, bool requireCompletedProfile = true)
            {
                return Task.FromResult(model_Result<UserSessionModel>.Success(
                    new UserSessionModel { Role = UserRole.Teacher, UserId = 4, SchoolId = 1 }));
            }
        }
    }
}
