using System.Linq;
using itexam_v2.Common.Enums;
using itexam_v2.Helpers;
using itexam_v2.Services.Questions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class ExamOptionDisplayTests
    {
        [TestCase(QuestionType.SingleChoice, "{\"selectedId\":\"D\"}")]
        [TestCase(QuestionType.MultipleChoice, "{\"selectedIds\":[\"D\",\"B\"]}")]
        public void ChoiceLabelsFollowDisplayOrderWhileOriginalIdsStillGrade(QuestionType type, string answer)
        {
            const string options = @"{""options"":[
                {""id"":""D"",""text"":""D. 4 tiêu chí""},
                {""id"":""C"",""text"":""3 tiêu chí""},
                {""id"":""B"",""text"":""B) 2 tiêu chí""},
                {""id"":""A"",""text"":""C. elegans""},
                {""id"":""E"",""text"":""2026-12-01T14:00:00+07:00""}
            ]}";

            var items = (JArray)JObject.Parse(ExamOptionDisplay.FormatJson(type, options))["options"];

            Assert.That(items.Select(item => (string)item["id"]), Is.EqualTo(new[] { "D", "C", "B", "A", "E" }));
            Assert.That(items.Select(item => (string)item["text"]),
                Is.EqualTo(new[] { "A. 4 tiêu chí", "B. 3 tiêu chí", "C. 2 tiêu chí", "D. C. elegans", "E. 2026-12-01T14:00:00+07:00" }));
            var pick = type == QuestionType.SingleChoice
                ? new JObject { ["selectedId"] = items[0]["id"] }
                : new JObject { ["selectedIds"] = new JArray(items[0]["id"], items[2]["id"]) };
            var grade = new QuestionStrategyFactory().GetStrategy(type)
                .Grade(answer, pick.ToString(), 1m, QuestionScoringRule.AllOrNothing);
            Assert.That(grade.Data.IsFullCorrect, Is.True);
        }

        [Test]
        public void StatementLabelsFollowDisplayOrderWithoutChangingTrueFalseKeys()
        {
            const string options = @"{""statements"":[
                {""id"":""c"",""content"":""c) Nhận định ba""},
                {""id"":""a"",""content"":""Nhận định một""},
                {""id"":""d"",""text"":""D. Nhận định bốn""},
                {""id"":""b"",""content"":""b) Nhận định hai""}
            ]}";
            var items = (JArray)JObject.Parse(ExamOptionDisplay.FormatJson(QuestionType.TrueFalseCluster, options))["statements"];

            Assert.That(items.Select(item => (string)item["id"]), Is.EqualTo(new[] { "c", "a", "d", "b" }));
            Assert.That(items.Select(item => (string)item["content"]),
                Is.EqualTo(new[] { "a) Nhận định ba", "b) Nhận định một", "c) Nhận định bốn", "d) Nhận định hai" }));
            const string key = @"{""answers"":{""a"":false,""b"":true,""c"":true,""d"":false}}";
            var picks = new JObject
            {
                [(string)items[0]["id"]] = true,
                [(string)items[1]["id"]] = false,
                [(string)items[2]["id"]] = false,
                [(string)items[3]["id"]] = true
            };
            var studentAnswer = new JObject { ["answers"] = picks };
            var grade = new QuestionStrategyFactory().GetStrategy(QuestionType.TrueFalseCluster)
                .Grade(key, studentAnswer.ToString(), 1m, QuestionScoringRule.AllOrNothing);
            Assert.That(grade.Data.IsFullCorrect, Is.True);
        }

        [Test]
        public void DisplayJsonDoesNotCloseTheScriptElement()
        {
            const string options = @"{""options"":[{""id"":""A"",""text"":""A. </script>""}]}";
            string display = ExamOptionDisplay.FormatJson(QuestionType.SingleChoice, options);

            Assert.That(display, Does.Not.Contain("</script>"));
            Assert.That((string)JObject.Parse(display)["options"][0]["text"], Is.EqualTo("A. </script>"));
        }
    }
}
