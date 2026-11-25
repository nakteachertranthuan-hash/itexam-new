using System.Collections.Generic;
using System.Linq;
using itexam_v2.Common.Enums;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Teacher;
using itexam_v2.Models.QuestionPayloads;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;
using itexam_v2.Services.Questions.Strategies;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace ItExam.Tests
{
    [TestFixture]
    public class OrderingQuestionTests
    {
        private static readonly string[] Ids = { "k7f2", "a91c", "x3pd", "m0qe" };

        private static string Options(params string[] ids)
        {
            return JsonConvert.SerializeObject(new OrderingOptionsPayload
            {
                Items = ids.Select(id => new OrderingItem { Id = id, Content = "Bước " + id }).ToList()
            });
        }

        private static string Order(params string[] ids)
        {
            return JsonConvert.SerializeObject(new OrderingAnswerPayload { Order = ids.ToList() });
        }

        [Test]
        public void FactoryResolvesOrdering()
        {
            Assert.That(new QuestionStrategyFactory().GetStrategy(QuestionType.Ordering), Is.InstanceOf<OrderingQuestionHelper>());
        }

        [Test]
        public void ValidPayloadIsAccepted()
        {
            Assert.That(new OrderingQuestionHelper().ValidatePayload(Options(Ids), Order(Ids)).IsSuccess, Is.True);
        }

        [TestCase(2)]
        [TestCase(9)]
        public void StepCountMustBeThreeToEight(int count)
        {
            var ids = Enumerable.Range(1, count).Select(i => "id" + i).ToArray();
            Assert.That(new OrderingQuestionHelper().ValidatePayload(Options(ids), Order(ids)).IsSuccess, Is.False);
        }

        [Test]
        public void DuplicateStepTextIsRejected()
        {
            var options = JsonConvert.SerializeObject(new OrderingOptionsPayload
            {
                Items = { new OrderingItem { Id = "a", Content = "Mở máy" }, new OrderingItem { Id = "b", Content = " mở MÁY " },
                    new OrderingItem { Id = "c", Content = "Tắt máy" } }
            });
            Assert.That(new OrderingQuestionHelper().ValidatePayload(options, Order("a", "b", "c")).IsSuccess, Is.False);
        }

        [Test]
        public void AnswerKeyMustMatchTheEnteredSteps()
        {
            var helper = new OrderingQuestionHelper();
            Assert.That(helper.ValidatePayload(Options(Ids), Order("k7f2", "a91c", "x3pd")).IsSuccess, Is.False);
            Assert.That(helper.ValidatePayload(Options(Ids), Order("a91c", "k7f2", "x3pd", "m0qe")).IsSuccess, Is.False);
            Assert.That(helper.ValidatePayload(Options("k7f2", "k7f2", "x3pd"), Order("k7f2", "k7f2", "x3pd")).IsSuccess, Is.False);
        }

        [Test]
        public void ClientOptionsAreShuffledUniformlyWithoutHidingTheCorrectOrder()
        {
            var helper = new OrderingQuestionHelper();
            var seen = new HashSet<string>();
            for (int i = 0; i < 600; i++)
            {
                var client = JsonConvert.DeserializeObject<OrderingOptionsPayload>(helper.BuildClientOptionsJson(Options("a", "b", "c"), false));
                var ids = client.Items.Select(item => item.Id).ToList();
                Assert.That(ids, Is.EquivalentTo(new[] { "a", "b", "c" }));
                seen.Add(string.Join(",", ids));
            }
            Assert.That(seen, Has.Count.EqualTo(6));
        }

        [Test]
        public void CorrectOrderEarnsFullScore()
        {
            var grade = new OrderingQuestionHelper().Grade(Order(Ids), Order(Ids), 2m, QuestionScoringRule.AllOrNothing).Data;
            Assert.That(grade.IsFullCorrect, Is.True);
            Assert.That(grade.EarnedScore, Is.EqualTo(2m));
        }

        [TestCase(QuestionScoringRule.AllOrNothing, 0)]
        [TestCase(QuestionScoringRule.PartialEqual, 1)]
        [TestCase(QuestionScoringRule.PartialProgressive, 1)]
        public void PartialCreditCountsStepsInTheirCorrectPosition(QuestionScoringRule rule, decimal expected)
        {
            var grade = new OrderingQuestionHelper().Grade(Order(Ids), Order("k7f2", "a91c", "m0qe", "x3pd"), 2m, rule).Data;
            Assert.That(grade.CorrectSubItems, Is.EqualTo(2));
            Assert.That(grade.TotalSubItems, Is.EqualTo(4));
            Assert.That(grade.IsFullCorrect, Is.False);
            Assert.That(grade.EarnedScore, Is.EqualTo(expected));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("{}")]
        [TestCase("{\"order\":[\"k7f2\",\"a91c\"]}")]
        [TestCase("{\"order\":[\"k7f2\",\"k7f2\",\"x3pd\",\"m0qe\"]}")]
        [TestCase("{\"order\":[\"k7f2\",\"a91c\",\"x3pd\",\"zzzz\"]}")]
        public void UntouchedOrIncompleteAnswersEarnNothing(string studentJson)
        {
            var grade = new OrderingQuestionHelper().Grade(Order(Ids), studentJson, 2m, QuestionScoringRule.PartialEqual);
            Assert.That(grade.IsSuccess, Is.True);
            Assert.That(grade.Data.CorrectSubItems, Is.Zero);
            Assert.That(grade.Data.EarnedScore, Is.Zero);
        }

        [Test]
        public void OrderingCanBeDrawnByTheExamMatrix()
        {
            Assert.That(ExamQuestionMatrix.TryParse("{\"1\":1,\"8\":2}", out var counts), Is.True);
            Assert.That(counts[QuestionType.Ordering], Is.EqualTo(2));
            Assert.That(ExamQuestionMatrix.TryParse("{\"6\":1}", out _), Is.False);
        }

        [Test]
        public void EditBetweenAttemptStartAndSubmissionCannotChangeOrderingGrading()
        {
            var question = new Question
            {
                QuestionType = QuestionType.Ordering,
                ScoringRule = QuestionScoringRule.PartialEqual,
                OptionsJson = Options(Ids),
                AnswerKeyJson = Order(Ids)
            };
            string studentAnswerAtStart = Order(Ids);
            var helper = new OrderingQuestionHelper();

            QuestionUpsertViewModel Edit() => new QuestionUpsertViewModel
            {
                QuestionType = question.QuestionType,
                ScoringRule = question.ScoringRule,
                ContentHtml = "Câu dẫn đã sửa",
                ExplanationHtml = "Giải thích mới",
                OptionsJson = "  " + JObject.Parse(question.OptionsJson).ToString(Formatting.Indented),
                AnswerKeyJson = question.AnswerKeyJson
            };

            Assert.That(TeacherExamManageService.ChangesOrderingGradingDefinition(question, Edit()), Is.False);

            var addedStep = Edit();
            addedStep.OptionsJson = Options(Ids.Concat(new[] { "z9yy" }).ToArray());
            addedStep.AnswerKeyJson = Order(Ids.Concat(new[] { "z9yy" }).ToArray());
            Assert.That(helper.Grade(addedStep.AnswerKeyJson, studentAnswerAtStart, 2m, question.ScoringRule).Data.EarnedScore,
                Is.EqualTo(0m), "grading against the edited key would erase earned credit");
            Assert.That(TeacherExamManageService.ChangesOrderingGradingDefinition(question, addedStep), Is.True);

            var reordered = Edit();
            reordered.AnswerKeyJson = Order(Ids.Reverse().ToArray());
            var renamedIds = Edit();
            renamedIds.OptionsJson = Options("n1", "n2", "n3", "n4");
            renamedIds.AnswerKeyJson = Order("n1", "n2", "n3", "n4");
            var newRule = Edit();
            newRule.ScoringRule = QuestionScoringRule.AllOrNothing;
            var newType = Edit();
            newType.QuestionType = QuestionType.SingleChoice;
            foreach (var edit in new[] { reordered, renamedIds, newRule, newType })
                Assert.That(TeacherExamManageService.ChangesOrderingGradingDefinition(question, edit), Is.True);

            Assert.That(helper.Grade(question.AnswerKeyJson, studentAnswerAtStart, 2m, question.ScoringRule).Data.EarnedScore,
                Is.EqualTo(2m));
        }

        [Test]
        public void RewordingATimestampStepCountsAsAGradingChange()
        {
            string Steps(string first) => JsonConvert.SerializeObject(new OrderingOptionsPayload
            {
                Items = new List<OrderingItem>
                {
                    new OrderingItem { Id = "a", Content = first },
                    new OrderingItem { Id = "b", Content = "Bước b" },
                    new OrderingItem { Id = "c", Content = "Bước c" }
                }
            });
            var question = new Question
            {
                QuestionType = QuestionType.Ordering,
                ScoringRule = QuestionScoringRule.PartialEqual,
                OptionsJson = Steps("2026-11-25T08:00:00+07:00"),
                AnswerKeyJson = Order("a", "b", "c")
            };
            var edit = new QuestionUpsertViewModel
            {
                QuestionType = QuestionType.Ordering,
                ScoringRule = QuestionScoringRule.PartialEqual,
                OptionsJson = Steps("2026-11-25T01:00:00Z"),
                AnswerKeyJson = Order("a", "b", "c")
            };
            Assert.That(TeacherExamManageService.ChangesOrderingGradingDefinition(question, edit), Is.True);
        }

        [Test]
        public void EditGuardLeavesOtherQuestionTypesUnchanged()
        {
            var single = new Question
            {
                QuestionType = QuestionType.SingleChoice,
                ScoringRule = QuestionScoringRule.AllOrNothing,
                OptionsJson = "{\"options\":[]}",
                AnswerKeyJson = "{\"correct\":\"A\"}"
            };
            var edit = new QuestionUpsertViewModel
            {
                QuestionType = QuestionType.SingleChoice,
                ScoringRule = QuestionScoringRule.PartialEqual,
                OptionsJson = "{\"options\":[1]}",
                AnswerKeyJson = "{\"correct\":\"B\"}"
            };
            Assert.That(TeacherExamManageService.ChangesOrderingGradingDefinition(single, edit), Is.False);
            edit.QuestionType = QuestionType.Ordering;
            Assert.That(TeacherExamManageService.ChangesOrderingGradingDefinition(single, edit), Is.True);
        }
    }
}
