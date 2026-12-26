using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers;
using itexam_v2.Helpers.Security;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Models.QuestionPayloads;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    [NonParallelizable]
    public class SecurityInputTests
    {
        private const string A = "{\"selectedId\":\"A\"}";
        private const string B = "{\"selectedId\":\"B\"}";
        private const string Options = "{\"options\":[{\"id\":\"A\",\"text\":\"Đáp án A\"},{\"id\":\"B\",\"text\":\"Đáp án B\"},{\"id\":\"C\",\"text\":\"C\"},{\"id\":\"D\",\"text\":\"D\"}]}";

        [TestCase("<ScRiPt>alert(1)</ScRiPt>")]
        [TestCase("<img src=x onerror=alert(1)>")]
        [TestCase("<svg><g onload=alert(1)><a xlink:href='javascript:alert(1)'>X</a></g></svg>")]
        [TestCase("<a href='jav&#x61;script&#58;alert(1)'>X</a>")]
        [TestCase("<a href='java&#x09;script:alert(1)'>X</a>")]
        [TestCase("<img src='data:image/svg+xml;base64,PHN2Zz4=' srcset='javascript:foo 1x'>")]
        [TestCase("<iframe srcdoc='<script>alert(1)</script>'></iframe>")]
        [TestCase("<object data='data:text/html,evil'></object><form action='/Exam/SubmitExam'><input name='x'></form>")]
        [TestCase("<p id='studentAnswersMap' name='action' style='background-image:url(javascript:alert(1));width:expression(alert(1));color:red'>X</p>")]
        [TestCase("<math><mtext><svg><foreignObject><img src=x onerror=alert(1)></foreignObject></svg></mtext></math>")]
        [TestCase("<noscript><p title='</noscript><img src=x onerror=alert(1)>'>X")]
        [TestCase("<p><a href='//unsafe.example.invalid'>X </a><img src='\\\\unsafe.example.invalid/foo'>")]
        public void RichTextRebuildDoesNotEmitActiveMarkup(string input)
        {
            string clean = RichTextHtml.Sanitize(input).ToLowerInvariant();
            Assert.That(clean, Does.Not.Contain("<script").And.Not.Contain("<svg").And.Not.Contain("<math")
                .And.Not.Contain("<iframe").And.Not.Contain("<object").And.Not.Contain("<form")
                .And.Not.Contain(" onerror=").And.Not.Contain(" onload=").And.Not.Contain(" srcdoc=")
                .And.Not.Contain(" srcset=").And.Not.Contain(" href=\"javascript:").And.Not.Contain("data:image/svg")
                .And.Not.Contain("background-image:").And.Not.Contain("expression(").And.Not.Contain(" id=").And.Not.Contain(" name=")
                .And.Not.Contain("href=\"//").And.Not.Contain("src=\"\\\\"));
        }

        [Test]
        public void RichTextPreservesVietnameseMathTablesFormattingAndRasterImages()
        {
            const string source = "<p style='color: rgb(12, 34, 56); text-align:center'>Tiếng Việt &amp; x<sup>2</sup> &lt; 10 <strong>đậm</strong></p>" +
                "<table><tbody><tr><td colspan='2'>Bảng</td></tr></tbody></table>" +
                "<img src='data:image/png;base64,AAAA' alt='Hình' width='80'>" +
                "<a href='https://example.invalid/lesson'>Link</a><video src='/Content/a.mp4'></video>";
            Assert.That(RichTextHtml.TrySanitize(source, out var clean), Is.True);
            Assert.That(clean, Does.Contain("Tiếng Việt &amp; x<sup>2</sup> &lt; 10 <strong>đậm</strong>")
                .And.Contain("text-align:center").And.Contain("color:rgb(12, 34, 56)")
                .And.Contain("<table>").And.Contain("colspan=\"2\"").And.Contain("data:image/png;base64,AAAA")
                .And.Contain("href=\"https://example.invalid/lesson\"").And.Contain("src=\"/Content/a.mp4\"")
                .And.Contain("controls preload=\"none\""));
            Assert.That(RichTextHtml.Sanitize(clean), Is.EqualTo(clean));
            Assert.That(RichTextHtml.TrySanitize(new string('x', RichTextHtml.MaxLength + 1), out var oversized), Is.False);
            Assert.That(oversized, Is.Empty);
        }

        [TestCase(QuestionType.SingleChoice)]
        [TestCase(QuestionType.MultipleChoice)]
        [TestCase(QuestionType.TrueFalseCluster)]
        [TestCase(QuestionType.FillInBlankDragDrop)]
        [TestCase(QuestionType.Matching)]
        [TestCase(QuestionType.Ordering)]
        [TestCase(QuestionType.CloudPractice)]
        public void AllScriptJsonPathsEncodeClosingScriptAndPreserveLiteralText(QuestionType type)
        {
            const string literal = "</ScRiPt><img src=x onerror=alert(1)> tiếng Việt";
            string raw = LegacyDisplayPayload(type, literal);
            string display = ExamOptionDisplay.FormatJson(type, raw);
            Assert.That(display, Does.Not.Contain("<").And.Not.Contain(">").And.Not.Contain(PrivateMetadata));
            if (type != QuestionType.CloudPractice)
                Assert.That(JObject.Parse(display).ToString(), Does.Contain(literal));
            else Assert.That((int)JObject.Parse(display)["appType"], Is.EqualTo(1));
            // The general authorized object formatter still safely escapes arbitrary literal text.
            string escaped = ExamOptionDisplay.FormatObjectJson(JsonConvert.SerializeObject(new { text = literal }));
            Assert.That(escaped, Does.Not.Contain("<").And.Not.Contain(">"));
            Assert.That((string)JObject.Parse(escaped)["text"], Is.EqualTo(literal));
            Assert.That(ExamOptionDisplay.FormatObjectJson("not json </script>", true), Is.EqualTo("null"));
            Assert.That(ExamOptionDisplay.FormatObjectJson("{\"selectedId\":\"A\",\"selectedId\":\"B\"}"), Is.EqualTo("{}"));
        }

        private const string PrivateMetadata = "G1_SYNTHETIC_PRIVATE_METADATA";
        private static readonly QuestionType[] DisplayTypes =
        {
            QuestionType.SingleChoice, QuestionType.MultipleChoice, QuestionType.TrueFalseCluster,
            QuestionType.FillInBlankDragDrop, QuestionType.Matching, QuestionType.Ordering, QuestionType.CloudPractice
        };

        private static string LegacyDisplayPayload(QuestionType type, string literal)
        {
            Func<string, string, string, JObject> item = (id, field, value) => new JObject
            {
                ["id"] = id, [field] = value, ["isCorrect"] = true,
                ["teacherNote"] = new JObject { ["answerKey"] = PrivateMetadata }
            };
            var payload = new JObject { ["answerKey"] = PrivateMetadata, ["teacherMetadata"] = "not for learner" };
            switch (type)
            {
                case QuestionType.SingleChoice:
                case QuestionType.MultipleChoice:
                    payload["options"] = new JArray(item("A", "text", literal), item("B", "text", "B"),
                        item("C", "text", "C"), item("D", "text", "D")); break;
                case QuestionType.TrueFalseCluster:
                    payload["statements"] = new JArray(item("a", "text", literal), item("b", "content", "B"),
                        item("c", "content", "C"), item("d", "content", "D")); break;
                case QuestionType.FillInBlankDragDrop:
                    payload["blankKeys"] = new JArray("1", "2"); payload["wordBank"] = new JArray(literal, "từ hai"); break;
                case QuestionType.Matching:
                    payload["leftColumn"] = new JArray(item("L1", "content", literal), item("L2", "content", "L2"));
                    payload["rightColumn"] = new JArray(item("R1", "content", "R1"), item("R2", "content", "R2")); break;
                case QuestionType.Ordering:
                    payload["items"] = new JArray(item("a", "content", literal), item("b", "content", "B"), item("c", "content", "C")); break;
                case QuestionType.CloudPractice:
                    payload["appType"] = 1; payload["templateFileId"] = PrivateMetadata; payload["rubric"] = PrivateMetadata; break;
            }
            return payload.ToString(Formatting.None);
        }

        private static void AssertDisplayShape(QuestionType type, string json, string literal)
        {
            Assert.That(json, Does.Not.Contain(PrivateMetadata).And.Not.Contain("isCorrect").And.Not.Contain("teacherMetadata")
                .And.Not.Contain("teacherNote").And.Not.Contain("answerKey").And.Not.Contain("templateFileId").And.Not.Contain("rubric"));
            var actual = JObject.Parse(json);
            string[] props;
            switch (type)
            {
                case QuestionType.SingleChoice:
                case QuestionType.MultipleChoice: props = new[] { "options" }; break;
                case QuestionType.TrueFalseCluster: props = new[] { "statements" }; break;
                case QuestionType.FillInBlankDragDrop: props = new[] { "blankKeys", "wordBank" }; break;
                case QuestionType.Matching: props = new[] { "leftColumn", "rightColumn" }; break;
                case QuestionType.Ordering: props = new[] { "items" }; break;
                default: props = new[] { "appType" }; break;
            }
            Assert.That(actual.Properties().Select(p => p.Name), Is.EquivalentTo(props));
            foreach (var arr in actual.Properties().Select(x => x.Value).OfType<JArray>())
            {
                foreach (var entry in arr.OfType<JObject>())
                    Assert.That(entry.Properties().Select(p => p.Name), Is.EquivalentTo(new[] { "id",
                        type == QuestionType.SingleChoice || type == QuestionType.MultipleChoice ? "text" : "content" }));
            }
            if (type == QuestionType.CloudPractice)
                Assert.That((int)actual["appType"], Is.EqualTo(1));
            else Assert.That(actual.ToString(), Does.Contain(literal));
        }

        [TestCase(QuestionType.SingleChoice)]
        [TestCase(QuestionType.MultipleChoice)]
        [TestCase(QuestionType.TrueFalseCluster)]
        [TestCase(QuestionType.FillInBlankDragDrop)]
        [TestCase(QuestionType.Matching)]
        [TestCase(QuestionType.Ordering)]
        [TestCase(QuestionType.CloudPractice)]
        public void StudentDisplayProjectsOnlyFieldAllowlistWithAndWithoutShuffle(QuestionType type)
        {
            const string literal = "Tiếng Việt & x < 2 </script><img src=x>";
            string raw = LegacyDisplayPayload(type, literal);
            var strategy = new QuestionStrategyFactory().GetStrategy(type);
            foreach (bool shuffle in new[] { false, true })
            {
                string active = strategy.BuildClientOptionsJson(raw, shuffle);
                AssertDisplayShape(type, active, literal);
                AssertDisplayShape(type, ExamOptionDisplay.FormatJson(type, active), literal);
            }
            // Released review displays original option order (not shuffled), with the same field allowlist.
            AssertDisplayShape(type, ExamOptionDisplay.FormatJson(type, raw), literal);
            Assert.That(raw, Does.Contain(PrivateMetadata), "Projection does not mutate authoring or snapshot material.");
        }

        [Test]
        public void InvalidDisplayShapeFailsClosedAndOrderingNeverReturnsRawFallback()
        {
            const string bad = "{\"items\":[{\"id\":\"a\",\"content\":null,\"answerKey\":\"hidden\"}],\"order\":[\"a\"]}";
            var strategy = new QuestionStrategyFactory().GetStrategy(QuestionType.Ordering);
            Assert.That(strategy.BuildClientOptionsJson(bad, false), Is.EqualTo("{}"));
            Assert.That(ExamOptionDisplay.FormatJson(QuestionType.Ordering, bad), Is.EqualTo("{}"));
            Assert.That(ExamOptionDisplay.FormatJson((QuestionType)999, "{\"answerKey\":\"hidden\"}"), Is.EqualTo("{}"));
            Assert.That(ExamOptionDisplay.FormatJson(QuestionType.CloudPractice, "{\"appType\":9999999999999999999}"), Is.EqualTo("{}"));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("null")]
        [TestCase("[]")]
        [TestCase("{'selectedId':'A'}")]
        [TestCase("{selectedId:\"A\"}")]
        [TestCase("{\"selectedId\":\"A\",}")]
        [TestCase("{\"selectedId\":/*comment*/\"A\"}")]
        [TestCase("{\"selectedId\":\"A\"}{}")]
        [TestCase("{\"selectedId\":null}")]
        [TestCase("{\"selectedId\":1}")]
        [TestCase("{\"selectedId\":\"A\",\"selectedId\":\"B\"}")]
        [TestCase("{\"selectedId\":\"A\",\"SelectedId\":\"B\"}")]
        [TestCase("{\"selectedId\":\"A\",\"unknown\":1}")]
        [TestCase("{\"selectedIds\":[\"A\",null]}")]
        [TestCase("{\"selectedIds\":[\"A\",\" a \"]}")]
        [TestCase("{\"answers\":{\"a\":\"false\"}}")]
        [TestCase("{\"filledBlanks\":{\"1\":null}}")]
        [TestCase("{\"pairs\":{\"a\":{\"value\":\"b\"}}}")]
        [TestCase("{\"order\":[\"a\",\"a\"]}")]
        [TestCase("{\"practice\":\"other\"}")]
        [TestCase("{\"answers\":{\"__proto__\":false}}")]
        [TestCase("{\"$type\":\"Anything\"}")]
        public void InvalidStudentPayloadRejected(string json)
        {
            Assert.That(QuestionJson.TryReadStudentAnswer(json, out _), Is.False);
        }

        [TestCase("{}", null)]
        [TestCase("{\"selectedId\":\"A\"}", QuestionType.SingleChoice)]
        [TestCase("{\"selectedIds\":[]}", QuestionType.MultipleChoice)]
        [TestCase("{\"selectedIds\":[\"A\",\"B\"]}", QuestionType.MultipleChoice)]
        [TestCase("{\"answers\":{\"a\":false,\"b\":true}}", QuestionType.TrueFalseCluster)]
        [TestCase("{\"filledBlanks\":{\"1\":\"Tiếng Việt & x < 2\"}}", QuestionType.FillInBlankDragDrop)]
        [TestCase("{\"filledBlanks\":{}}", QuestionType.FillInBlankDragDrop)]
        [TestCase("{\"pairs\":{\"a\":\"b\"}}", QuestionType.Matching)]
        [TestCase("{\"order\":[\"a\",\"b\",\"c\"]}", QuestionType.Ordering)]
        [TestCase("{\"practice\":\"opened\"}", QuestionType.CloudPractice)]
        [TestCase("{\"practice\":\"uploaded\"}", QuestionType.CloudPractice)]
        public void ValidStudentPayloadRetainsTypeAndEmptyDraft(string json, QuestionType? type)
        {
            Assert.That(QuestionJson.TryReadStudentAnswer(json, out var actual), Is.True);
            Assert.That(actual, Is.EqualTo(type));
        }

        [Test]
        public void JsonDepthLengthItemAndBatchLimitsAreBounded()
        {
            string longValue = "{\"filledBlanks\":{\"1\":\"" + new string('x', QuestionJson.MaxAnswerLength) + "\"}}";
            Assert.That(QuestionJson.TryReadStudentAnswer(longValue, out _), Is.False);
            string deep = "{\"a\":" + new string('[', 12) + "0" + new string(']', 12) + "}";
            Assert.That(QuestionJson.TryReadObject(deep, QuestionJson.MaxOptionsLength, out _), Is.False);
            var largeMap = new JObject();
            for (int i = 0; i < 129; i++) largeMap["id" + i] = false;
            Assert.That(QuestionJson.TryReadStudentAnswer(new JObject { ["answers"] = largeMap }.ToString(Formatting.None), out _), Is.False);
            var tooMany = Enumerable.Range(1, QuestionJson.MaxBatchAnswers + 1).Select(x => Input(1, x, A, 0)).ToList();
            Assert.That(ExamWorkflowService.ValidFinalAnswerBatch(tooMany), Is.False);
            Assert.That(ExamWorkflowService.ValidFinalAnswerBatch(new[] { Input(1, 1, A, 0), Input(1, 1, B, 0) }), Is.False);
            Assert.That(ExamWorkflowService.ValidFinalAnswerBatch(new[] { Input(1, 1, A, 0), null }), Is.False);
        }

        [TestCase(QuestionType.SingleChoice, "{\"selectedId\":null}")]
        [TestCase(QuestionType.MultipleChoice, "{\"selectedIds\":[\"A\",null]}")]
        [TestCase(QuestionType.MultipleChoice, "{\"selectedIds\":[\"A\",\"a\"]}")]
        [TestCase(QuestionType.TrueFalseCluster, "{\"answers\":{\"a\":null}}")]
        [TestCase(QuestionType.TrueFalseCluster, "{\"answers\":{\"a\":1}}")]
        [TestCase(QuestionType.FillInBlankDragDrop, "{\"filledBlanks\":{\"1\":null}}")]
        [TestCase(QuestionType.Matching, "{\"pairs\":{\"a\":null}}")]
        [TestCase(QuestionType.Ordering, "{\"order\":[\"a\",\"a\",\"b\"]}")]
        public void InvalidKeysReturnGradeFailureNotExceptionOrFabricatedScore(QuestionType type, string key)
        {
            var result = new QuestionStrategyFactory().GetStrategy(type).Grade(key, A, 1m, QuestionScoringRule.AllOrNothing);
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Data, Is.Null);
        }

        [Test]
        public void AuthoringRejectsNullDuplicateAndUnknownOptionIds()
        {
            var strategy = new QuestionStrategyFactory().GetStrategy(QuestionType.SingleChoice);
            Assert.That(strategy.ValidatePayload(Options, A).IsSuccess, Is.True);
            Assert.That(strategy.ValidatePayload(Options, "{\"selectedId\":\"missing\"}").IsSuccess, Is.False);
            Assert.That(strategy.ValidatePayload(Options.Replace("{\"id\":\"B\",\"text\":\"Đáp án B\"}", "null"), A).IsSuccess, Is.False);
            Assert.That(strategy.ValidatePayload(Options.Replace("\"id\":\"B\"", "\"id\":\"a\""), A).IsSuccess, Is.False);
            var tf = new QuestionStrategyFactory().GetStrategy(QuestionType.TrueFalseCluster);
            string statements = "{\"statements\":[{\"id\":\"a\",\"content\":\"1\"},{\"id\":\"b\",\"content\":\"2\"},{\"id\":\"c\",\"content\":\"3\"},{\"id\":\"d\",\"content\":\"4\"}]}";
            Assert.That(tf.ValidatePayload(statements, "{\"answers\":{\"a\":true,\"b\":false,\"c\":true,\"d\":false}}").IsSuccess, Is.True);
            Assert.That(tf.ValidatePayload(statements, "{\"answers\":{\"a\":true,\"b\":false,\"c\":true,\"d\":false,\"extra\":true}}").IsSuccess, Is.False);
            Assert.That(QuestionJson.KeyMatchesOptions(QuestionType.SingleChoice, Options, "{\"selectedId\":\"unknown\"}"), Is.False);
        }

        [Test]
        public void InvalidPinnedGradeFailsExplicitlyWithoutChangingScore()
        {
            var answer = new ExamAttemptAnswer { QuestionId = 1, QuestionTypeAtStart = QuestionType.SingleChoice,
                OptionsJsonAtStart = Options, AnswerKeyJsonAtStart = "{\"selectedId\":\"missing\"}",
                StudentAnswerJson = A, MaxScoreAtStart = 1m, EarnedScore = .5m, IsCorrect = true };
            Assert.Throws<ExamWorkflowService.InvalidQuestionGradeException>(() =>
                ExamWorkflowService.GradeAnswer(answer, null, false, new QuestionStrategyFactory()));
            Assert.That(answer.EarnedScore, Is.EqualTo(.5m));
            Assert.That(answer.IsCorrect, Is.True);
        }

        [Test]
        public async Task HostileAutosaveAndFinalBatchPreserveSqlAckAndTimeoutReconciles()
        {
            string cs = PrivateSql();
            var fixture = await CreateFixture(cs);
            using (var db = Context(cs))
            {
                var save = await Service(db, fixture.Student).SaveSingleAnswerAsync(Input(fixture.Attempt, fixture.First, A, 0));
                Assert.That(save.IsSuccess, Is.True, save.Message);
                Assert.That(save.Data, Is.EqualTo("1"));
            }
            foreach (string bad in new[] { null, "not json", "{\"selectedId\":null}", "{\"selectedId\":\"A\",\"selectedId\":\"B\"}",
                "{\"answers\":{\"a\":true}}", "{\"selectedId\":\"" + new string('x', QuestionJson.MaxAnswerLength) + "\"}" })
            {
                using (var db = Context(cs))
                {
                    var result = await Service(db, fixture.Student).SaveSingleAnswerAsync(Input(fixture.Attempt, fixture.First, bad, 1));
                    Assert.That(result.IsSuccess, Is.False);
                }
                AssertDraft(cs, fixture);
            }
            using (var db = Context(cs))
            {
                // Exact replay of the last ACK is still recognised.
                var retry = await Service(db, fixture.Student).SaveSingleAnswerAsync(Input(fixture.Attempt, fixture.First, A, 0));
                Assert.That(retry.IsSuccess, Is.True);
                Assert.That(retry.Data, Is.EqualTo("1"));
            }
            foreach (var invalid in new[]
            {
                new List<SaveAnswerInputModel> { Input(fixture.Attempt, fixture.First, B, 1), Input(fixture.Attempt, fixture.Second, "null", 0) },
                new List<SaveAnswerInputModel> { Input(fixture.Attempt, fixture.First, B, 1), Input(fixture.Attempt, fixture.Second, "{\"answers\":{\"a\":true}}", 0) },
                new List<SaveAnswerInputModel> { Input(fixture.Attempt, fixture.First, B, 1), Input(fixture.Attempt, fixture.First, A, 1) }
            })
            {
                using (var db = Context(cs))
                {
                    var result = await Service(db, fixture.Student).SubmitAndGradeExamAsync(new SubmitExamInputModel
                    { AttemptId = fixture.Attempt, FinalAnswers = invalid });
                    Assert.That(result.IsSuccess, Is.False);
                }
                AssertDraft(cs, fixture);
            }
            using (var db = Context(cs))
            {
                var attempt = db.ExamAttempts.Single(a => a.Id == fixture.Attempt);
                attempt.ExpiresAt = DateTime.Now.AddSeconds(-2);
                await db.SaveChangesAsync();
            }
            using (var db = Context(cs))
            {
                var result = await Service(db, fixture.Student).SubmitAndGradeExamAsync(new SubmitExamInputModel
                {
                    AttemptId = fixture.Attempt,
                    IsTimeoutAutoSubmit = true,
                    FinalAnswers = new List<SaveAnswerInputModel> { Input(fixture.Attempt, fixture.First, B, 1), Input(fixture.Attempt, fixture.First, A, 1) }
                });
                Assert.That(result.IsSuccess, Is.True, result.Message);
            }
            using (var db = Context(cs))
            {
                var attempt = db.ExamAttempts.Include(a => a.Answers).Single(a => a.Id == fixture.Attempt);
                Assert.That(attempt.Status, Is.EqualTo(ExamAttemptStatus.TimeoutSubmitted));
                Assert.That(attempt.Answers.Single(a => a.QuestionId == fixture.First).StudentAnswerJson, Is.EqualTo(A));
                Assert.That(attempt.Answers.Single(a => a.QuestionId == fixture.First).AnswerRevision, Is.EqualTo(1));
                Assert.That(attempt.TotalScore, Is.EqualTo(1m));
            }
        }

        [Test]
        public async Task InvalidHistoricalPinnedKeyBlocksSqlGradeBeforeAnyFinalAnswerMutation()
        {
            string cs = PrivateSql();
            var fixture = await CreateFixture(cs);
            using (var db = Context(cs))
            {
                var save = await Service(db, fixture.Student).SaveSingleAnswerAsync(Input(fixture.Attempt, fixture.First, A, 0));
                Assert.That(save.IsSuccess, Is.True, save.Message);
            }
            using (var db = Context(cs))
            {
                var invalid = db.ExamAttemptAnswers.Single(a => a.AttemptId == fixture.Attempt && a.QuestionId == fixture.Second);
                invalid.AnswerKeyJsonAtStart = "{\"selectedId\":null}";
                await db.SaveChangesAsync();
            }
            using (var db = Context(cs))
            {
                var result = await Service(db, fixture.Student).SubmitAndGradeExamAsync(new SubmitExamInputModel
                {
                    AttemptId = fixture.Attempt,
                    FinalAnswers = new List<SaveAnswerInputModel> { Input(fixture.Attempt, fixture.First, B, 1) }
                });
                Assert.That(result.IsSuccess, Is.False);
                Assert.That(result.Message, Is.EqualTo(ExamWorkflowService.InvalidStoredKeyMessage));
            }
            AssertDraft(cs, fixture);
        }

        [Test]
        public async Task ExpiredCorruptPinnedKeyDoesNotPreventHealthySqlSweep()
        {
            string cs = PrivateSql();
            var invalid = await CreateFixture(cs);
            var healthy = await CreateFixture(cs);
            foreach (var fixture in new[] { invalid, healthy })
            {
                using (var db = Context(cs))
                {
                    var result = await Service(db, fixture.Student).SaveSingleAnswerAsync(Input(fixture.Attempt, fixture.First, A, 0));
                    Assert.That(result.IsSuccess, Is.True, result.Message);
                }
            }
            using (var db = Context(cs))
            {
                db.ExamAttempts.Single(a => a.Id == invalid.Attempt).ExpiresAt = DateTime.Now.AddMinutes(-2);
                db.ExamAttempts.Single(a => a.Id == healthy.Attempt).ExpiresAt = DateTime.Now.AddMinutes(-1);
                db.ExamAttemptAnswers.Single(a => a.AttemptId == invalid.Attempt && a.QuestionId == invalid.Second).AnswerKeyJsonAtStart = "{\"selectedId\":null}";
                await db.SaveChangesAsync();
            }
            using (var db = Context(cs))
            {
                await Service(db, invalid.Student).FinalizeExpiredAttemptsAsync(new UserSessionModel { Role = UserRole.Admin });
            }
            AssertDraft(cs, invalid);
            using (var db = Context(cs))
            {
                var attempt = db.ExamAttempts.Include(a => a.Answers).Single(a => a.Id == healthy.Attempt);
                Assert.That(attempt.Status, Is.EqualTo(ExamAttemptStatus.TimeoutSubmitted));
                Assert.That(attempt.TotalScore, Is.EqualTo(1m));
                Assert.That(attempt.Answers.Single(a => a.QuestionId == healthy.First).AnswerRevision, Is.EqualTo(1));
            }
        }

        [Test]
        public async Task ReadOnlyInventoryUsesExactValidatorAndDoesNotRepairMalformedQuestion()
        {
            var fixtureSql = new SqlConnectionStringBuilder(PrivateSql()) { InitialCatalog = "ITExam_KeyInventory_" + Guid.NewGuid().ToString("N") };
            string previousSql = Environment.GetEnvironmentVariable("ITEXAM_KEY_INVENTORY_SQL");
            string previousCatalog = Environment.GetEnvironmentVariable("ITEXAM_KEY_INVENTORY_CATALOG");
            try
            {
                new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(fixtureSql.ConnectionString, "System.Data.SqlClient") }).Update();
                Environment.SetEnvironmentVariable("ITEXAM_KEY_INVENTORY_SQL", fixtureSql.ConnectionString);
                Environment.SetEnvironmentVariable("ITEXAM_KEY_INVENTORY_CATALOG", fixtureSql.InitialCatalog);
                Assert.That(QuestionKeyInventory.Run(), Is.Zero, "Seeded valid key inventory");
                int id;
                using (var db = Context(fixtureSql.ConnectionString))
                {
                    var q = db.Questions.First(x => x.QuestionType == QuestionType.SingleChoice);
                    id = q.Id;
                    q.AnswerKeyJson = "{\"selectedId\":null}";
                    db.SaveChanges();
                }
                Assert.That(QuestionKeyInventory.Run(), Is.EqualTo(2), "Malformed current key blocks gate");
                using (var db = Context(fixtureSql.ConnectionString))
                    Assert.That(db.Questions.Single(q => q.Id == id).AnswerKeyJson, Is.EqualTo("{\"selectedId\":null}"));
                foreach (bool pinnedMissingMaximum in new[] { false, true })
                {
                    var missing = await CreateFixture(fixtureSql.ConnectionString);
                    using (var db = Context(fixtureSql.ConnectionString))
                    {
                        var attempt = db.ExamAttempts.Include(a => a.Answers).Single(a => a.Id == missing.Attempt);
                        var answer = attempt.Answers.Single(a => a.QuestionId == missing.First);
                        db.ExamQuestions.Remove(db.ExamQuestions.Single(q => q.ExamId == attempt.ExamId && q.QuestionId == missing.First));
                        if (pinnedMissingMaximum) answer.MaxScoreAtStart = null;
                        else answer.QuestionTypeAtStart = null;
                        await db.SaveChangesAsync();
                    }
                }
                foreach (bool ambiguous in new[] { false, true })
                {
                    var legacy = await CreateFixture(fixtureSql.ConnectionString);
                    using (var db = Context(fixtureSql.ConnectionString))
                    {
                        var answer = db.ExamAttemptAnswers.Single(a => a.AttemptId == legacy.Attempt && a.QuestionId == legacy.First);
                        answer.StudentAnswerJson = ambiguous ? "{\"selectedId\":\"A\",\"selectedId\":\"B\"}" : "{'selectedId':'A','legacyExtra':true}";
                        answer.AnswerRevision = 1;
                        await db.SaveChangesAsync();
                    }
                }
                // Verify all reason counters, not just an already failing aggregate.
                var oldOut = Console.Out;
                using (var aggregate = new System.IO.StringWriter())
                {
                    int result;
                    try { Console.SetOut(aggregate); result = QuestionKeyInventory.Run(); }
                    finally { Console.SetOut(oldOut); }
                    Assert.That(result, Is.EqualTo(2));
                    var counts = aggregate.ToString();
                    Assert.That(counts, Does.Contain("missing_question_link=1").And.Contain("unknown_maximum=1")
                        .And.Contain("invalid_key_schema=1").And.Contain("ambiguous_ack=1").And.Contain("compatible_legacy_ack=1"));
                    TestContext.Progress.WriteLine(counts);
                }
                Environment.SetEnvironmentVariable("ITEXAM_KEY_INVENTORY_CATALOG", "ITExam_KeyInventory_wrong_marker");
                Assert.That(QuestionKeyInventory.Run(), Is.EqualTo(1), "Wrong expected catalog fails before connection");
            }
            finally
            {
                Environment.SetEnvironmentVariable("ITEXAM_KEY_INVENTORY_SQL", previousSql);
                Environment.SetEnvironmentVariable("ITEXAM_KEY_INVENTORY_CATALOG", previousCatalog);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task UnlocatedHistoricalGradeSourceCannotFabricateZeroSqlReceipt(bool pinnedMissingMaximum)
        {
            string cs = PrivateSql();
            var fixture = await CreateFixture(cs);
            using (var db = Context(cs))
            {
                var save = await Service(db, fixture.Student).SaveSingleAnswerAsync(Input(fixture.Attempt, fixture.First, A, 0));
                Assert.That(save.IsSuccess, Is.True, save.Message);
            }
            using (var db = Context(cs))
            {
                var attempt = db.ExamAttempts.Include(a => a.Answers).Single(a => a.Id == fixture.Attempt);
                var answer = attempt.Answers.Single(a => a.QuestionId == fixture.First);
                var link = db.ExamQuestions.Single(q => q.ExamId == attempt.ExamId && q.QuestionId == fixture.First);
                db.ExamQuestions.Remove(link);
                if (pinnedMissingMaximum) answer.MaxScoreAtStart = null;
                else answer.QuestionTypeAtStart = null;
                await db.SaveChangesAsync();
            }
            using (var db = Context(cs))
            {
                var result = await Service(db, fixture.Student).SubmitAndGradeExamAsync(new SubmitExamInputModel
                {
                    AttemptId = fixture.Attempt,
                    FinalAnswers = new List<SaveAnswerInputModel> { Input(fixture.Attempt, fixture.First, B, 1) }
                });
                Assert.That(result.IsSuccess, Is.False);
                Assert.That(result.Message, Is.EqualTo(ExamWorkflowService.InvalidStoredKeyMessage));
            }
            AssertDraft(cs, fixture);
        }

        [Test]
        public void MissingLinkCurrentPracticeKeepsExistingManualGradingFallback()
        {
            var manual = new ExamAttemptAnswer { QuestionId = 1 };
            Assert.That(ExamWorkflowService.GradeAnswer(manual, null, true, new QuestionStrategyFactory()), Is.Zero);
            Assert.That(manual.RequiresManualGrading, Is.True);
            var ordinary = new ExamAttemptAnswer { QuestionId = 1, StudentAnswerJson = A, EarnedScore = .5m, IsCorrect = true };
            Assert.Throws<ExamWorkflowService.InvalidQuestionGradeException>(() =>
                ExamWorkflowService.GradeAnswer(ordinary, null, false, new QuestionStrategyFactory()));
            Assert.That(ordinary.EarnedScore, Is.EqualTo(.5m));
            Assert.That(ordinary.IsCorrect, Is.True);
        }

        [Test]
        public void UnicodeSurrogatePairsArePreservedButMalformedUnicodeRejected()
        {
            string valid = "{\"filledBlanks\":{\"1\":\"Tiếng Việt \\uD83D\\uDE00\"}}";
            Assert.That(QuestionJson.TryReadStudentAnswer(valid, out _), Is.True);
            Assert.That(QuestionJson.TryReadStudentAnswer("{\"filledBlanks\":{\"1\":\"\\uD83D\"}}", out _), Is.False);
            Assert.That(QuestionJson.TryReadStudentAnswer("{\"filledBlanks\":{\"1\":\"\\uDE00\"}}", out _), Is.False);
        }

        [Test]
        public void ExportSyntheticBrowserCorpus()
        {
            // Synthetic fixtures only. Used by independent headless HTML5 browser proof;
            // no database records, personal data or configuration in the artifact.
            var hostile = new[]
            {
                "<script>window.__xss=1</script>",
                "<img src=x onerror='window.__xss=1'>",
                "<a href='jav&#x61;script&#58;window.__xss=1'>Link</a>",
                "<svg><g onload='window.__xss=1'></g></svg>",
                "<math><mtext><svg><foreignObject><img src=x onerror=window.__xss=1></foreignObject></svg></mtext></math>",
                "<iframe srcdoc='<script>parent.__xss=1</script>'></iframe>",
                "<p title='{{1}} onerror=window.__xss=1'>Tiếng Việt &lt;img src=x onerror=window.__xss=1&gt; {{1}} <strong>{{2}}</strong></p>",
                "<img alt='{{1}} onerror=window.__xss=1' src='data:image/svg+xml;base64,PHN2Zz4='>",
                "<p id='itexamBlankText' name='document' style='color:red;background-image:url(javascript:alert(1))'>{{1}}</p>",
                "<noscript><p title='</noscript><img src=x onerror=window.__xss=1>'>X"
            };
            const string scriptLiteral = "</script><img src=x onerror=window.__xss=1> tiếng Việt";
            var payload = new
            {
                fragments = hostile.Select(RichTextHtml.Sanitize).ToArray(),
                json = ExamOptionDisplay.FormatObjectJson(JsonConvert.SerializeObject(new { text = scriptLiteral })),
                literal = scriptLiteral,
                projectionMarker = PrivateMetadata,
                displayOptions = DisplayTypes.Select(type => new
                {
                    type = (int)type,
                    json = ExamOptionDisplay.FormatJson(type, LegacyDisplayPayload(type, scriptLiteral))
                }).ToArray()
            };
            string output = System.IO.Path.Combine(TestContext.CurrentContext.WorkDirectory, "g1-browser-corpus.json");
            System.IO.File.WriteAllText(output, JsonConvert.SerializeObject(payload), new System.Text.UTF8Encoding(false));
            Assert.That(System.IO.File.Exists(output), Is.True);
        }

        [TestCase("{\"selectedId\":\"A\",\"legacyExtra\":true}")]
        [TestCase("{'selectedId':'A'}")]
        [TestCase("{\"SelectedId\":\"A\"}")]
        public void UnambiguousLegacyAcknowledgementMatchesOldTypedParserWithoutRewriting(string raw)
        {
            // Characterize the old grading behavior explicitly, then compare in-memory normalization.
            var old = JsonConvert.DeserializeObject<SingleChoiceAnswerPayload>(raw);
            Assert.That(old.SelectedId, Is.EqualTo("A"));
            Assert.That(QuestionJson.ReadStoredAnswer(raw, QuestionType.SingleChoice, out var canonical),
                Is.EqualTo(QuestionJson.StoredAnswerKind.CompatibleLegacy));
            Assert.That(JObject.Parse(canonical).Count, Is.EqualTo(1));
            Assert.That((string)JObject.Parse(canonical)["selectedId"], Is.EqualTo(old.SelectedId));
            var rendered = ExamOptionDisplay.FormatStoredStudentAnswerJson(QuestionType.SingleChoice, raw, out bool review);
            Assert.That(review, Is.False);
            Assert.That((string)JObject.Parse(rendered)["selectedId"], Is.EqualTo("A"));
        }

        [TestCase("{\"selectedId\":\"A\",\"selectedId\":\"B\"}")]
        [TestCase("{\"selectedId\":1}")]
        [TestCase("{\"selectedId\":\"A\",\"answers\":{\"a\":true}}")]
        [TestCase("{\"unknown\":true}")]
        [TestCase("not-json")]
        public void AmbiguousHistoricalAcknowledgementRequiresReview(string raw)
        {
            Assert.That(QuestionJson.ReadStoredAnswer(raw, QuestionType.SingleChoice, out _),
                Is.EqualTo(QuestionJson.StoredAnswerKind.Ambiguous));
            Assert.That(ExamOptionDisplay.FormatStoredStudentAnswerJson(QuestionType.SingleChoice, raw, out var review), Is.EqualTo("null"));
            Assert.That(review, Is.True);
        }

        [Test]
        public async Task HistoricalAckCompatibilityPreservesSqlBytesAndAmbiguousAckHolds()
        {
            string cs = PrivateSql();
            foreach (bool ambiguous in new[] { false, true })
            {
                var fixture = await CreateFixture(cs);
                using (var db = Context(cs))
                {
                    Assert.That((await Service(db, fixture.Student).SaveSingleAnswerAsync(Input(fixture.Attempt, fixture.First, A, 0))).IsSuccess, Is.True);
                }
                string raw = ambiguous ? "{\"selectedId\":\"A\",\"selectedId\":\"B\"}" :
                    "{'selectedId':'A','legacyExtra':true}";
                // Simulate an old version's acknowledged write in the disposable fixture; do not
                // use the new autosave path, which correctly rejects noncanonical new writes.
                using (var db = Context(cs))
                {
                    var answer = db.ExamAttemptAnswers.Single(a => a.AttemptId == fixture.Attempt && a.QuestionId == fixture.First);
                    answer.StudentAnswerJson = raw;
                    await db.SaveChangesAsync();
                }
                using (var db = Context(cs))
                {
                    var result = await Service(db, fixture.Student).SubmitAndGradeExamAsync(new SubmitExamInputModel { AttemptId = fixture.Attempt });
                    Assert.That(result.IsSuccess, Is.EqualTo(!ambiguous), result.Message);
                    if (ambiguous) Assert.That(result.Message, Is.EqualTo(ExamWorkflowService.AmbiguousStoredAnswerMessage));
                }
                using (var db = Context(cs))
                {
                    var attempt = db.ExamAttempts.Include(a => a.Answers).Single(a => a.Id == fixture.Attempt);
                    var answer = attempt.Answers.Single(a => a.QuestionId == fixture.First);
                    Assert.That(answer.StudentAnswerJson, Is.EqualTo(raw));
                    Assert.That(answer.AnswerRevision, Is.EqualTo(1));
                    Assert.That(attempt.Status, Is.EqualTo(ambiguous ? ExamAttemptStatus.Doing : ExamAttemptStatus.Submitted));
                    Assert.That(attempt.TotalScore, Is.EqualTo(ambiguous ? 0m : 1m));
                }
            }
        }

        [Test]
        public async Task LegacyOptionMetadataNeverLeaksThroughActiveAndResultPolicySql()
        {
            string cs = PrivateSql();
            const string literal = "Tiếng Việt </script><img src=x>";
            string legacy = LegacyDisplayPayload(QuestionType.SingleChoice, literal);
            Assert.That(QuestionJson.KeyMatchesOptions(QuestionType.SingleChoice, legacy, A), Is.True,
                "The exact historically accepted key/options remain gradeable.");
            Assert.That(QuestionJson.ValidAuthoringOptions(QuestionType.SingleChoice, legacy), Is.False,
                "New authoring rejects unknown fields; this fixture represents historical data.");
            var fixture = await CreateFixture(cs, legacy, allowResults: false);
            using (var db = Context(cs))
            {
                var active = await Service(db, fixture.Student).StartOrResumeAttemptAsync(fixture.Exam);
                Assert.That(active.IsSuccess, Is.True, active.Message);
                Assert.That(active.Data.AttemptId, Is.EqualTo(fixture.Attempt));
                var shown = active.Data.Questions.Single(q => q.QuestionId == fixture.First);
                AssertDisplayShape(QuestionType.SingleChoice, shown.ClientOptionsJson, literal);
                AssertDisplayShape(QuestionType.SingleChoice, ExamOptionDisplay.FormatJson(shown.QuestionType, shown.ClientOptionsJson), literal);
                Assert.That(JsonConvert.SerializeObject(active.Data), Does.Not.Contain(PrivateMetadata).And.Not.Contain("AnswerKeyJson"));
                Assert.That((await Service(db, fixture.Student).SaveSingleAnswerAsync(Input(fixture.Attempt, fixture.First, A, 0))).IsSuccess, Is.True);
            }
            using (var db = Context(cs))
            {
                var receipt = await Service(db, fixture.Student).SubmitAndGradeExamAsync(new SubmitExamInputModel { AttemptId = fixture.Attempt });
                Assert.That(receipt.IsSuccess, Is.True, receipt.Message);
                Assert.That(receipt.Data.TotalScore, Is.Null);
            }
            using (var db = Context(cs))
            {
                var hidden = await Service(db, fixture.Student).GetAttemptResultAsync(fixture.Attempt, fixture.Student);
                Assert.That(hidden.IsSuccess, Is.True, hidden.Message);
                Assert.That(hidden.Data.ReceiptOnly, Is.True);
                Assert.That(hidden.Data.QuestionReviews, Is.Empty);
                Assert.That(JsonConvert.SerializeObject(hidden.Data), Does.Not.Contain(PrivateMetadata).And.Not.Contain("AnswerKeyJson"));

                // Authorized system-admin reviewer still sees the explicit released grading key
                // but not arbitrary teacher fields in display options.
                var reviewer = await Service(db, fixture.Student).GetAttemptResultAsync(fixture.Attempt,
                    new UserSessionModel { Role = UserRole.Admin }, includeFocusEvents: false);
                Assert.That(reviewer.IsSuccess, Is.True, reviewer.Message);
                var staffReview = reviewer.Data.QuestionReviews.Single(r => r.QuestionId == fixture.First);
                Assert.That(staffReview.AnswerKeyJson, Is.EqualTo(A));
                AssertDisplayShape(staffReview.QuestionType, staffReview.OptionsJson, literal);

                var exam = db.Exams.Single(e => e.Id == fixture.Exam);
                exam.AllowStudentViewResult = true;
                await db.SaveChangesAsync();
            }
            using (var db = Context(cs))
            {
                var released = await Service(db, fixture.Student).GetAttemptResultAsync(fixture.Attempt, fixture.Student);
                Assert.That(released.IsSuccess, Is.True, released.Message);
                Assert.That(released.Data.ReceiptOnly, Is.False);
                Assert.That(released.Data.TotalScore, Is.EqualTo(1m));
                var review = released.Data.QuestionReviews.Single(r => r.QuestionId == fixture.First);
                Assert.That(review.AnswerKeyJson, Is.EqualTo(A));
                AssertDisplayShape(review.QuestionType, review.OptionsJson, literal);
                AssertDisplayShape(review.QuestionType, ExamOptionDisplay.FormatJson(review.QuestionType, review.OptionsJson), literal);
                Assert.That(JsonConvert.SerializeObject(released.Data), Does.Not.Contain(PrivateMetadata));
                var raw = db.ExamAttemptAnswers.Single(a => a.AttemptId == fixture.Attempt && a.QuestionId == fixture.First);
                Assert.That(raw.OptionsJsonAtStart, Is.EqualTo(legacy));
                Assert.That(raw.AnswerKeyJsonAtStart, Is.EqualTo(A));
                Assert.That(raw.StudentAnswerJson, Is.EqualTo(A));
                Assert.That(raw.AnswerRevision, Is.EqualTo(1));
                Assert.That(raw.EarnedScore, Is.EqualTo(1m));
            }
        }

        private static SaveAnswerInputModel Input(int attempt, int question, string payload, long revision) => new SaveAnswerInputModel
        {
            AttemptId = attempt, QuestionId = question, StudentAnswerJson = payload, ExpectedAnswerRevision = revision
        };

        private static string PrivateSql()
        {
            string configured = Environment.GetEnvironmentVariable("ITEXAM_ATTEMPT_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured))
                Assert.Ignore("Set ITEXAM_ATTEMPT_TEST_SQL for fresh private LocalDB SQL fixture.");
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_AttemptRace_"));
            Assert.That(sql.FailoverPartner, Is.Empty);
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(System.Web.Hosting.HostingEnvironment.IsHosted, Is.False);
            new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient") }).Update();
            return sql.ConnectionString;
        }

        private sealed class Fixture { public UserSessionModel Student; public int Exam, Attempt, First, Second; }
        private static async Task<Fixture> CreateFixture(string cs, string firstOptions = Options, bool allowResults = true)
        {
            var fixture = new Fixture();
            int examId;
            using (var db = Context(cs))
            {
                var user = db.Users.Single(u => u.Username == "hs_khoi6");
                fixture.Student = new UserSessionModel { UserId = user.Id, Role = UserRole.Student, Grade = GradeLevel.Grade6,
                    SchoolId = user.SchoolId, ClassId = user.ClassId };
                Func<Question> create = () => new Question { SchoolId = user.SchoolId, CreatedByUserId = user.Id,
                    Grade = GradeLevel.Grade6, QuestionType = QuestionType.SingleChoice, ContentHtml = "<p>QA</p>",
                    OptionsJson = Options, AnswerKeyJson = A, IsActive = true };
                Question first = create(), second = create();
                first.OptionsJson = firstOptions;
                var exam = new Exam { Title = "Security QA " + Guid.NewGuid().ToString("N"), Grade = GradeLevel.Grade6,
                    IsPublished = true, MaxAttempts = 1, DurationMinutes = 30, SchoolId = user.SchoolId,
                    CreatedByUserId = user.Id, AllowStudentViewResult = allowResults, EnableFocusMonitoring = false };
                exam.ExamQuestions.Add(new ExamQuestion { Question = first, Score = 1m, OrderIndex = 1 });
                exam.ExamQuestions.Add(new ExamQuestion { Question = second, Score = 1m, OrderIndex = 2 });
                db.Exams.Add(exam);
                await db.SaveChangesAsync();
                examId = exam.Id; fixture.Exam = examId; fixture.First = first.Id; fixture.Second = second.Id;
            }
            using (var db = Context(cs))
            {
                var start = await Service(db, fixture.Student).StartOrResumeAttemptAsync(examId);
                Assert.That(start.IsSuccess, Is.True, start.Message);
                fixture.Attempt = start.Data.AttemptId;
            }
            return fixture;
        }

        private static void AssertDraft(string cs, Fixture fixture)
        {
            using (var db = Context(cs))
            {
                var attempt = db.ExamAttempts.Include(a => a.Answers).Single(a => a.Id == fixture.Attempt);
                var first = attempt.Answers.Single(a => a.QuestionId == fixture.First);
                var second = attempt.Answers.Single(a => a.QuestionId == fixture.Second);
                Assert.That(attempt.Status, Is.EqualTo(ExamAttemptStatus.Doing));
                Assert.That(first.StudentAnswerJson, Is.EqualTo(A));
                Assert.That(first.AnswerRevision, Is.EqualTo(1));
                Assert.That(second.StudentAnswerJson, Is.Null);
                Assert.That(second.AnswerRevision, Is.Zero);
                Assert.That(attempt.TotalScore, Is.Zero);
            }
        }

        private static ItExamDbContext Context(string cs)
        {
            var db = new ItExamDbContext(); db.Database.Connection.ConnectionString = cs; return db;
        }

        private static ExamWorkflowService Service(ItExamDbContext db, UserSessionModel student) =>
            new ExamWorkflowService(db, new StudentAuth(student), new QuestionStrategyFactory());

        private sealed class StudentAuth : IAuthVerificationService
        {
            private readonly UserSessionModel _student;
            internal StudentAuth(UserSessionModel student) { _student = student; }
            public Task<model_Result<UserSessionModel>> VerifyActiveSessionAsync(bool forceDbCheck = false, bool requireCompletedProfile = true) =>
                Task.FromResult(model_Result<UserSessionModel>.Success(_student));
        }
    }
}
