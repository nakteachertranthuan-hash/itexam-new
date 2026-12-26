using System;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using NUnit.Framework;
using R = itexam_v2.Tests.CompatibilityInventory.Reason;

namespace itexam_v2.Tests
{
    [TestFixture]
    [NonParallelizable]
    public class CompatibilityInventoryTests
    {
        [Test]
        public void BenignCanonicalizationDoesNotClaimContentLoss()
        {
            const string input = "<P style='color: red; text-align:center'>Tiếng Việt &amp; x<sup>2</sup></P>" +
                "<img src='data:image/png;base64,AAAA' alt='Ảnh'><a href='https://example.invalid/a'>Link</a>";
            var item = CompatibilityInventory.Inspect(input);
            Assert.That(item.ByteChanged, Is.True);
            Assert.That(item.Review, Is.EqualTo(R.None), "Only serialization/automatic safe policy attributes changed.");
        }

        [Test]
        public void MathSvgIframeAndActiveAttributeLossAreFlaggedWithoutPayloadEcho()
        {
            const string input = "<p class='lesson'>x<math><mfrac><mn>1</mn><mn>2</mn></mfrac></math>" +
                "<svg><text>diagram</text></svg><iframe src='https://example.invalid/f'></iframe>" +
                "<img src='data:image/svg+xml;base64,AAAA' onerror='alert(1)' style='position:fixed;color:red'></p>";
            var item = CompatibilityInventory.Inspect(input);
            Assert.That(item.ByteChanged, Is.True);
            foreach (R flag in new[] { R.MathMl, R.Svg, R.FrameEmbed, R.EventAttribute, R.ElementLoss,
                R.UrlChanged, R.StyleChanged, R.OtherAttributeLoss, R.TextChanged })
                Assert.That((item.Review & flag) != 0, Is.True, flag.ToString());
        }

        [Test]
        public void OversizedAndBlankAreDistinct()
        {
            Assert.That(CompatibilityInventory.Inspect(null, oversized: true).Review, Is.EqualTo(R.Oversized));
            Assert.That(CompatibilityInventory.Inspect(new string('x', RichTextHtml.MaxLength + 1)).Review, Is.EqualTo(R.Oversized));
            Assert.That(CompatibilityInventory.Inspect(null).Blank, Is.True);
            Assert.That(CompatibilityInventory.Inspect(" ").Review, Is.EqualTo(R.None));
        }

        [Test]
        public void CombinedCompatibilityScanCountsOnlyOrdinarySurfacesAndDoesNotRepairSyntheticSql()
        {
            string configured = Environment.GetEnvironmentVariable("ITEXAM_ATTEMPT_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Private CI LocalDB required.");
            var source = new SqlConnectionStringBuilder(configured);
            Assert.That(source.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(source.IntegratedSecurity, Is.True);
            Assert.That(source.InitialCatalog, Does.StartWith("ITExam_AttemptRace_"));
            Assert.That(source.AttachDBFilename, Is.Empty);
            Assert.That(source.FailoverPartner, Is.Empty);
            Assert.That(System.Web.Hosting.HostingEnvironment.IsHosted, Is.False);
            var copy = new SqlConnectionStringBuilder(source.ConnectionString)
            { InitialCatalog = "ITExam_KeyInventory_Compat_" + Guid.NewGuid().ToString("N") };
            new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(copy.ConnectionString, "System.Data.SqlClient") }).Update();

            const string privateMarker = "SYNTHETIC_DO_NOT_ECHO_CONTENT";
            const string math = "<p>formula<math><mfrac><mn>1</mn><mn>2</mn></mfrac></math></p>";
            const string svg = "<svg><text>diagram</text></svg>";
            const string iframe = "<iframe src='https://example.invalid/content'></iframe>";
            string legacy = math + svg + iframe + privateMarker;
            int questionId, richLessonId, interactiveId, videoId, topicId, snapshotId, doingId;
            using (var db = Context(copy.ConnectionString))
            {
                var teacher = db.Users.Single(u => u.Username == "gv_tinhoc");
                var student = db.Users.Single(u => u.Username == "hs_khoi6");
                var q = db.Questions.Single(x => x.QuestionType == QuestionType.SingleChoice);
                questionId = q.Id;
                q.ContentHtml = legacy;
                var lesson = db.Lessons.First(l => l.ContentType == LessonContentType.RichText);
                richLessonId = lesson.Id;
                lesson.ContentHtml = math + privateMarker;
                var topic = db.PracticeTopics.Single(t => t.AppType == WorkspaceAppType.GoogleDocs);
                topicId = topic.Id;
                topic.InstructionsHtml = iframe + privateMarker;
                Func<LessonContentType, Lesson> lessonFixture = type => new Lesson
                {
                    Title = "QA exempt " + type + Guid.NewGuid().ToString("N"),
                    Grade = GradeLevel.Grade6, ContentType = type, ContentHtml = legacy,
                    IsPublished = true, CreatedByUserId = teacher.Id, SchoolId = teacher.SchoolId, SubjectId = lesson.SubjectId
                };
                var interactive = lessonFixture(LessonContentType.InteractiveHtml);
                var video = lessonFixture(LessonContentType.Video);
                db.Lessons.Add(interactive); db.Lessons.Add(video);
                db.SaveChanges();
                interactiveId = interactive.Id; videoId = video.Id;
                db.LessonInteractivePackages.Add(new LessonInteractivePackage
                {
                    LessonId = interactive.Id, Version = 1, Html = "<script>" + privateMarker + "</script>",
                    Sha256 = new string('0', 64), SizeBytes = privateMarker.Length, UploadedByUserId = teacher.Id,
                    UploadedAtUtc = DateTime.UtcNow
                });
                var examId = db.ExamQuestions.First(e => e.QuestionId == q.Id).ExamId;
                var submitted = new ExamAttempt
                {
                    ExamId = examId, StudentId = student.Id, ClassId = student.ClassId,
                    Status = ExamAttemptStatus.Submitted, StartTime = DateTime.Now.AddMinutes(-35),
                    ExpiresAt = DateTime.Now.AddMinutes(-5), SubmitTime = DateTime.Now.AddMinutes(-10), TotalScore = 1m
                };
                var doing = new ExamAttempt
                {
                    ExamId = examId, StudentId = student.Id, ClassId = student.ClassId, AttemptNumber = 2,
                    Status = ExamAttemptStatus.Doing, StartTime = DateTime.Now, ExpiresAt = DateTime.Now.AddMinutes(20)
                };
                db.ExamAttempts.Add(submitted); db.ExamAttempts.Add(doing);
                db.SaveChanges();
                var before = new ExamAttemptAnswer
                {
                    AttemptId = submitted.Id, QuestionId = q.Id, QuestionTypeAtStart = q.QuestionType,
                    MaxScoreAtStart = 1m, OptionsJsonAtStart = q.OptionsJson, AnswerKeyJsonAtStart = q.AnswerKeyJson,
                    ContentHtmlAtStart = svg + privateMarker, ExplanationHtmlAtStart = iframe,
                    StudentAnswerJson = "{\"selectedId\":\"A\"}", AnswerRevision = 1, EarnedScore = 1m
                };
                var current = new ExamAttemptAnswer
                {
                    AttemptId = doing.Id, QuestionId = q.Id, QuestionTypeAtStart = q.QuestionType,
                    MaxScoreAtStart = 1m, OptionsJsonAtStart = q.OptionsJson, AnswerKeyJsonAtStart = q.AnswerKeyJson,
                    ContentHtmlAtStart = "<p>ordinary</p>", StudentAnswerJson = "{'selectedId':'A','legacyExtra':true}", AnswerRevision = 7
                };
                db.ExamAttemptAnswers.Add(before); db.ExamAttemptAnswers.Add(current);
                db.SaveChanges();
                snapshotId = before.Id; doingId = current.Id;
            }

            string[] vars = { "ITEXAM_KEY_INVENTORY_SQL", "ITEXAM_KEY_INVENTORY_CATALOG", "ITEXAM_COMPATIBILITY_MODE" };
            var old = vars.Select(Environment.GetEnvironmentVariable).ToArray();
            var oldOut = Console.Out;
            try
            {
                Environment.SetEnvironmentVariable(vars[0], copy.ConnectionString);
                Environment.SetEnvironmentVariable(vars[1], copy.InitialCatalog);
                Environment.SetEnvironmentVariable(vars[2], null);
                Assert.That(CompatibilityInventory.Run(includeKeys: true), Is.EqualTo(1), "Explicit restored-copy selector is mandatory.");
                Environment.SetEnvironmentVariable(vars[2], "RESTORED_COPY_ONLY");
                using (var output = new StringWriter())
                {
                    int result;
                    try { Console.SetOut(output); result = CompatibilityInventory.Run(includeKeys: true); }
                    finally { Console.SetOut(oldOut); }
                    Assert.That(result, Is.EqualTo(2), "Affected ordinary markup must hold; compatible historical ACK is counted.");
                    string report = output.ToString();
                    Assert.That(report, Does.Not.Contain(privateMarker).And.Not.Contain("https://example.invalid")
                        .And.Not.Contain("selectedId").And.Not.Contain("legacyExtra"));
                    string question = Line(report, "markup question_content type=1 scope=1");
                    Assert.That(question, Does.Contain("review=1").And.Contain("mathml=1").And.Contain("svg=1").And.Contain("frame_embed=1"));
                    string rich = Line(report, "markup lesson_rich_content type=0 scope=1");
                    Assert.That(rich, Does.Contain("total=1").And.Contain("review=1").And.Contain("mathml=1").And.Contain("svg=0").And.Contain("frame_embed=0"));
                    Assert.That(Line(report, "markup snapshot_content type=1 scope=2"), Does.Contain("svg=1").And.Contain("review=1"));
                    Assert.That(Line(report, "markup snapshot_explanation type=1 scope=2"), Does.Contain("frame_embed=1"));
                    Assert.That(Line(report, "markup practice_instructions type=1 scope=1"), Does.Contain("frame_embed=1"));
                    Assert.That(report, Does.Contain("lesson_exempt type=1 scope=1 count=1 content_read=0")
                        .And.Contain("lesson_exempt type=2 scope=1 count=1 content_read=0")
                        .And.Contain("compatible_legacy_ack=1").And.Contain("Compatibility gate=HOLD"));
                    TestContext.Progress.WriteLine(report);
                }
                using (var db = Context(copy.ConnectionString))
                {
                    Assert.That(db.Questions.Single(q => q.Id == questionId).ContentHtml, Is.EqualTo(legacy));
                    Assert.That(db.Lessons.Single(l => l.Id == richLessonId).ContentHtml, Is.EqualTo(math + privateMarker));
                    Assert.That(db.Lessons.Single(l => l.Id == interactiveId).ContentHtml, Is.EqualTo(legacy));
                    Assert.That(db.Lessons.Single(l => l.Id == videoId).ContentHtml, Is.EqualTo(legacy));
                    Assert.That(db.LessonInteractivePackages.Single(x => x.LessonId == interactiveId).Html, Is.EqualTo("<script>" + privateMarker + "</script>"));
                    Assert.That(db.PracticeTopics.Single(t => t.Id == topicId).InstructionsHtml, Is.EqualTo(iframe + privateMarker));
                    Assert.That(db.ExamAttemptAnswers.Single(a => a.Id == snapshotId).ContentHtmlAtStart, Is.EqualTo(svg + privateMarker));
                    var ack = db.ExamAttemptAnswers.Single(a => a.Id == doingId);
                    Assert.That(ack.StudentAnswerJson, Is.EqualTo("{'selectedId':'A','legacyExtra':true}"));
                    Assert.That(ack.AnswerRevision, Is.EqualTo(7));
                }
                Environment.SetEnvironmentVariable(vars[1], copy.InitialCatalog + "_wrong");
                Assert.That(CompatibilityInventory.Run(includeKeys: false), Is.EqualTo(1), "Wrong exact catalog fails closed.");
            }
            finally
            {
                Console.SetOut(oldOut);
                for (int i = 0; i < vars.Length; i++) Environment.SetEnvironmentVariable(vars[i], old[i]);
            }
        }

        private static string Line(string report, string starts) => report.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Single(x => x.StartsWith(starts, StringComparison.Ordinal));
        private static ItExamDbContext Context(string cs)
        {
            var db = new ItExamDbContext(); db.Database.Connection.ConnectionString = cs; return db;
        }
    }
}
