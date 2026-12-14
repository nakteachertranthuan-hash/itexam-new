using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web.Mvc;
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
        public void InteractiveLessonsAreHiddenFromStudentsAndTeacherPackagesUseSchoolAndSubjectScope()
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
            Assert.That(LessonScope.ForStudent(lessons, student).Select(l => l.Id), Is.EqualTo(new[] { 3 }));
            Assert.That(LessonScope.OpenForStudent(lessons, student).Select(l => l.Id), Is.EqualTo(new[] { 3 }));
            var subjects = new[] { 2 };
            Assert.That(LessonScope.InteractivePackagesForTeacher(packages, lessons, student, subjects, 0), Is.Empty);
            foreach (int id in new[] { 0, 4 })
                Assert.That(LessonScope.InteractivePackagesForTeacher(packages, lessons, teacher, subjects, id).Single().LessonId, Is.EqualTo(id));
            foreach (int id in new[] { 1, 2, 3 })
                Assert.That(LessonScope.InteractivePackagesForTeacher(packages, lessons, teacher, subjects, id), Is.Empty);
        }

        [TestCase(nameof(LessonController.PreviewInteractive), false)]
        [TestCase(nameof(LessonController.InteractiveFrame), false)]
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
