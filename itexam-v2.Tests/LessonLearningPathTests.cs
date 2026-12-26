using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Filters;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Lessons;
using itexam_v2.Services.Lessons;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class LessonLearningPathTests
    {
        [Test]
        public void LockedLessonsStayInCatalogButOnlyOpenLessonsAreAccessibleToStudents()
        {
            var student = new UserSessionModel { Role = UserRole.Student, SchoolId = 1, Grade = GradeLevel.Grade6 };
            var teacher = new UserSessionModel { Role = UserRole.Teacher, SchoolId = 1 };
            var lessons = new[]
            {
                new Lesson { Id = 1, SchoolId = 1, Grade = GradeLevel.Grade6 },
                new Lesson { Id = 2, SchoolId = 1, Grade = GradeLevel.Grade6, IsLocked = true },
                new Lesson { Id = 3, SchoolId = 1, Grade = GradeLevel.Grade6, IsPublished = false },
                new Lesson { Id = 4, SchoolId = 2, Grade = GradeLevel.Grade6 },
                new Lesson { Id = 5, SchoolId = 1, Grade = GradeLevel.Grade7 }
            }.AsQueryable();

            Assert.That(LessonScope.ForStudent(lessons, student).Select(l => l.Id), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(LessonScope.OpenForStudent(lessons, student).Select(l => l.Id), Is.EqualTo(new[] { 1 }));
            Assert.That(LessonScope.ForTeacher(lessons, teacher, new[] { 1 }).Select(l => l.Id), Does.Contain(2).And.Contain(3));

            lessons.Single(l => l.Id == 2).IsLocked = false;
            Assert.That(LessonScope.OpenForStudent(lessons, student).Select(l => l.Id), Is.EqualTo(new[] { 1, 2 }));
        }

        [TestCase(nameof(LessonController.DeleteLesson))]
        [TestCase(nameof(LessonController.SetLessonAvailability))]
        public void LessonManagementActionsRequirePostAntiforgeryAndVerifiedTeacher(string action)
        {
            var method = typeof(LessonController).GetMethod(action);
            Assert.That(method.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null);
            Assert.That(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);
            var auth = method.GetCustomAttribute<CustomAuthAttribute>();
            Assert.That(auth.VerifyWithDatabase, Is.True);
            var allowedRoles = typeof(CustomAuthAttribute).GetField("_allowedRoles", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(allowedRoles.GetValue(auth), Is.EqualTo(new[] { UserRole.Teacher }));
        }

        [Test]
        public void TeacherCanAccessTheirOwnLessonsInTheirSchoolRegardlessOfSubject()
        {
            var teacher = new UserSessionModel { UserId = 9, Role = UserRole.Teacher, SchoolId = 1 };
            var lessons = new[]
            {
                new Lesson { Id = 1, SchoolId = 1, SubjectId = 1, CreatedByUserId = 9 },
                new Lesson { Id = 2, SchoolId = 1, SubjectId = 1, CreatedByUserId = 10 },
                new Lesson { Id = 3, SchoolId = 2, SubjectId = 1, CreatedByUserId = 9 },
                new Lesson { Id = 4, SchoolId = 1, SubjectId = 2, CreatedByUserId = 10 },
                new Lesson { Id = 5, SubjectId = 1, CreatedByUserId = 9 }
            }.AsQueryable();

            Assert.That(LessonScope.ForTeacher(lessons, teacher, new[] { 2 }).Select(l => l.Id),
                Is.EqualTo(new[] { 1, 4 }));
        }

        [Test]
        public void PreviewableLessonDoesNotExposeInstructionWhenTeacherLacksTheTopicSubject()
        {
            var teacher = new UserSessionModel { UserId = 9, Role = UserRole.Teacher, SchoolId = 1 };
            var topic = new PracticeTopic { SchoolId = 1, SubjectId = 1, InstructionFileId = "private-pdf" };
            var lesson = new Lesson { SchoolId = 1, SubjectId = 1, CreatedByUserId = 9, PracticeTopic = topic };
            var otherSubjects = new[] { 2 };

            Assert.That(LessonScope.ForTeacher(new[] { lesson }.AsQueryable(), teacher, otherSubjects).Single(), Is.SameAs(lesson));
            Assert.That(LessonScope.CanPreviewPracticeInstruction(topic, teacher, otherSubjects), Is.False);
            Assert.That(LessonScope.CanPreviewPracticeInstruction(topic, teacher, new[] { 1 }), Is.True);
        }

        [Test]
        public void ExistingPracticeTopicMayBeKeptWithoutOpeningOtherUnassignedTopics()
        {
            var topics = new[]
            {
                new PracticeTopic { Id = 1, SchoolId = 1, SubjectId = 2, IsPublished = true },
                new PracticeTopic { Id = 2, SchoolId = 1, SubjectId = 2, IsPublished = true },
                new PracticeTopic { Id = 3, SchoolId = 1, SubjectId = 1, IsPublished = true },
                new PracticeTopic { Id = 4, SchoolId = 2, SubjectId = 2, IsPublished = true }
            }.AsQueryable();
            Assert.That(LessonScope.SelectablePracticeTopics(topics, 1, new[] { 1 }).Select(p => p.Id),
                Is.EqualTo(new[] { 3 }));
            Assert.That(LessonScope.SelectablePracticeTopics(topics, 1, new[] { 1 }, 1).Select(p => p.Id),
                Is.EqualTo(new[] { 1, 3 }));
            Assert.That(LessonScope.SelectablePracticeTopics(topics, 1, new[] { 1 }, 4).Select(p => p.Id),
                Is.EqualTo(new[] { 3 }));
        }

        [Test]
        public void ValidateAndNormalizeQuiz_AcceptsValidQ1AndQ2AndNormalizesIds()
        {
            var questions = new List<LessonQuizQuestion>
            {
                new LessonQuizQuestion
                {
                    QuestionType = QuestionType.SingleChoice,
                    Content = "Thiết bị nào dùng để nhập dữ liệu?",
                    Options = new List<LessonQuizOption>
                    {
                        new LessonQuizOption { Id = "1", Text = "Bàn phím" },
                        new LessonQuizOption { Id = "2", Text = "Màn hình" },
                        new LessonQuizOption { Id = "3", Text = "Loa" }
                    },
                    CorrectOptionIds = new List<string> { "1" },
                    Explanation = "Bàn phím là thiết bị vào."
                },
                new LessonQuizQuestion
                {
                    QuestionType = QuestionType.MultipleChoice,
                    Content = "Chọn các thiết bị ra:",
                    Options = new List<LessonQuizOption>
                    {
                        new LessonQuizOption { Id = "x", Text = "Màn hình" },
                        new LessonQuizOption { Id = "y", Text = "Máy in" },
                        new LessonQuizOption { Id = "z", Text = "Chuột" }
                    },
                    CorrectOptionIds = new List<string> { "x", "y" }
                }
            };

            bool ok = LessonLearningPath.ValidateAndNormalizeQuiz(questions, out var normalized, out string err);

            Assert.That(ok, Is.True, err);
            Assert.That(normalized.Count, Is.EqualTo(2));
            Assert.That(normalized[0].Id, Is.EqualTo("q1"));
            Assert.That(normalized[0].CorrectOptionIds, Is.EqualTo(new[] { "A" }));
            Assert.That(normalized[1].Id, Is.EqualTo("q2"));
            Assert.That(normalized[1].CorrectOptionIds, Is.EqualTo(new[] { "A", "B" }));
        }

        [Test]
        public void ValidateAndNormalizeQuiz_RejectsNonQ1Q2OrInvalidAnswerCounts()
        {
            // Non-Q1/Q2 question type
            var unsupported = new List<LessonQuizQuestion>
            {
                new LessonQuizQuestion
                {
                    QuestionType = QuestionType.TrueFalseCluster,
                    Content = "Câu đúng sai",
                    Options = new List<LessonQuizOption>
                    {
                        new LessonQuizOption { Id = "A", Text = "Đúng" },
                        new LessonQuizOption { Id = "B", Text = "Sai" }
                    },
                    CorrectOptionIds = new List<string> { "A" }
                }
            };
            Assert.That(LessonLearningPath.ValidateAndNormalizeQuiz(unsupported, out _, out string err1), Is.False);
            Assert.That(err1, Does.Contain("{Q1}"));

            // Q2 with only 1 correct answer
            var badQ2 = new List<LessonQuizQuestion>
            {
                new LessonQuizQuestion
                {
                    QuestionType = QuestionType.MultipleChoice,
                    Content = "Câu nhiều lựa chọn",
                    Options = new List<LessonQuizOption>
                    {
                        new LessonQuizOption { Id = "A", Text = "1" },
                        new LessonQuizOption { Id = "B", Text = "2" }
                    },
                    CorrectOptionIds = new List<string> { "A" }
                }
            };
            Assert.That(LessonLearningPath.ValidateAndNormalizeQuiz(badQ2, out _, out string err2), Is.False);
            Assert.That(err2, Does.Contain("{Q2}"));
        }

        private const string ValidQuizJson = "[{\"Id\":\"original\",\"QuestionType\":1,\"Content\":\"Tiếng Việt: <code>😀\",\"Options\":[{\"Id\":\"A\",\"Text\":\"Một\"},{\"Id\":\"B\",\"Text\":\"\"},{\"Id\":\"C\",\"Text\":\"Hai\"}],\"CorrectOptionIds\":[\"C\"],\"Explanation\":null}]";

        [Test]
        public void StrictQuizAuthoringPreservesLiteralTextAndBlankOptionPlaceholder()
        {
            Assert.That(LessonLearningPath.ValidateAndNormalizeQuiz(ValidQuizJson, out var normalized, out var questions, out var error), Is.True, error);
            Assert.That(questions.Count, Is.EqualTo(1));
            Assert.That(questions[0].Content, Is.EqualTo("Tiếng Việt: <code>😀"));
            Assert.That(questions[0].Id, Is.EqualTo("q1"));
            Assert.That(questions[0].Options.Select(o=>o.Text), Is.EqualTo(new[] {"Một","Hai"}));
            Assert.That(questions[0].CorrectOptionIds, Is.EqualTo(new[] {"B"}));
            Assert.That(LessonLearningPath.TryParseStoredQuiz(normalized, out var stored), Is.True);
            Assert.That(LessonLearningPath.GradeQuiz(stored,new[] {new LessonQuizAnswerInput { QuestionId="q1", SelectedOptionIds=new List<string>{"B"} }}).Score, Is.EqualTo(10m));
            Assert.That(LessonLearningPath.ValidateAndNormalizeQuiz("[]",out var empty,out _,out _),Is.True);
            Assert.That(empty,Is.Null);
        }

        [TestCase("null")]
        [TestCase("{}")]
        [TestCase("[null]")]
        [TestCase("[{\"QuestionType\":1,\"QuestionType\":2}]")]
        [TestCase("[{\"QuestionType\":1,\"questiontype\":2}]")]
        [TestCase("[{\"__proto__\":{},\"QuestionType\":1}]")]
        [TestCase("[{\"QuestionType\":1,\"Content\":{\"value\":\"text\"}}]")]
        [TestCase("[{\"QuestionType\":1,\"Content\":\"x\"},]")]
        [TestCase("[{'QuestionType':1}]")]
        [TestCase("[/*legacy*/]")]
        [TestCase("[[[[[[[[[[0]]]]]]]]]]")]
        public void StrictQuizAuthoringRejectsMalformedRootExtensionsAndAmbiguity(string raw)
        {
            Assert.That(LessonLearningPath.ValidateAndNormalizeQuiz(raw,out var normalized,out _,out var error),Is.False);
            Assert.That(normalized,Is.Null);
            Assert.That(error,Is.Not.Empty);
        }

        [Test]
        public void StrictQuizAuthoringRejectsCoercionDuplicateUnknownAndBlankKeyReferences()
        {
            foreach(var raw in new[]
            {
                ValidQuizJson.Replace("\"QuestionType\":1","\"QuestionType\":\"1\""),
                ValidQuizJson.Replace("\"QuestionType\":1","\"QuestionType\":1.0"),
                ValidQuizJson.Replace("\"QuestionType\":1","\"QuestionType\":true"),
                ValidQuizJson.Replace("\"QuestionType\":1","\"QuestionType\":1,\"unknown\":1"),
                ValidQuizJson.Replace("\"Id\":\"C\"","\"Id\":\"a\""),
                ValidQuizJson.Replace("\"CorrectOptionIds\":[\"C\"]","\"CorrectOptionIds\":[\"C\",\"c\"]"),
                ValidQuizJson.Replace("\"CorrectOptionIds\":[\"C\"]","\"CorrectOptionIds\":[\"D\"]"),
                ValidQuizJson.Replace("\"CorrectOptionIds\":[\"C\"]","\"CorrectOptionIds\":[\"B\"]"),
                ValidQuizJson.Replace("\"Text\":\"Một\"","\"Text\":1"),
                ValidQuizJson.Replace("\"Text\":\"Một\"","\"Text\":null"),
                ValidQuizJson.Replace("\"Id\":\"A\"","\"Id\":\"A\",\"meta\":true"),
                ValidQuizJson.Replace("\"Content\":\"Tiếng Việt: <code>😀\"","\"Content\":\"\\uD800\""),
                ValidQuizJson.Substring(0,ValidQuizJson.Length-1)+","+ValidQuizJson.Substring(1)
            })
                Assert.That(LessonLearningPath.ValidateAndNormalizeQuiz(raw, out _, out _, out _), Is.False);
        }

        [Test]
        public void QuizAuthoringLimitsRawCharactersDepthQuestionsOptionsAndStringsAtBoundaries()
        {
            var exact=ValidQuizJson+new string(' ',LessonLearningPath.MaxQuizJsonLength-ValidQuizJson.Length);
            Assert.That(LessonLearningPath.ValidateAndNormalizeQuiz(exact,out _,out _,out _),Is.True);
            Assert.That(LessonLearningPath.ValidateAndNormalizeQuiz(exact+" ",out _,out _,out _),Is.False);
            string Build(int questions,int options,int textLength) => Newtonsoft.Json.JsonConvert.SerializeObject(
                Enumerable.Range(1,questions).Select(i=>new { Id="q"+i, QuestionType=1, Content=new string('x',textLength),
                    Options=Enumerable.Range(1,options).Select(j=>new {Id="o"+j, Text="Text"+j}), CorrectOptionIds=new[]{"o1"} }));
            Assert.That(LessonLearningPath.ValidateAndNormalizeQuiz(Build(50,6,10),out _,out _,out _),Is.True);
            Assert.That(LessonLearningPath.ValidateAndNormalizeQuiz(Build(51,6,10),out _,out _,out _),Is.False);
            Assert.That(LessonLearningPath.ValidateAndNormalizeQuiz(Build(1,7,10),out _,out _,out _),Is.False);
            Assert.That(LessonLearningPath.ValidateAndNormalizeQuiz(Build(1,6,8192),out _,out _,out _),Is.True);
            Assert.That(LessonLearningPath.ValidateAndNormalizeQuiz(Build(1,6,8193),out _,out _,out _),Is.False);
        }

        [Test]
        public void StoredQuizLegacySyntaxAndIdsReadWithoutRewritingOrInventingScore()
        {
            const string legacy="[{ 'id':'old-quiz', 'questionType':'SingleChoice', 'content':'Older text', 'options':[{'id':'X','text':'one'},{'id':'Y','text':'two'}], 'correctOptionIds':['Y'], 'legacyLabel':'unchanged' }]";
            Assert.That(LessonLearningPath.TryParseStoredQuiz(legacy,out var questions),Is.True);
            Assert.That(questions.Single().Id,Is.EqualTo("old-quiz"));
            Assert.That(questions.Single().CorrectOptionIds,Is.EqualTo(new[]{"Y"}));
            _ = LessonLearningPath.GradeQuiz(questions,new[]{new LessonQuizAnswerInput{QuestionId="old-quiz",SelectedOptionIds=new List<string>{"Y"}}});
            Assert.That(LessonLearningPath.GradeQuiz(questions,new[]{new LessonQuizAnswerInput{QuestionId="old-quiz",SelectedOptionIds=new List<string>{"Y"}}}).Score,Is.EqualTo(10m));
            Assert.That(LessonLearningPath.TryParseStoredQuiz(legacy.Replace("['Y']","[]"),out _),Is.False);
            Assert.That(LessonLearningPath.TryParseStoredQuiz(legacy.Replace("'id':'Y'","'id':'X'"),out _),Is.False);
            Assert.That(LessonLearningPath.TryParseStoredQuiz(legacy.Replace("'questionType':'SingleChoice'","'questionType':'SingleChoice','QuestionType':2"),out _),Is.False);
        }

        [Test]
        public void GradeQuiz_ScoresQ1AndQ2AndFlagsWeakContentBelowPassScore()
        {
            var questions = new List<LessonQuizQuestion>
            {
                new LessonQuizQuestion
                {
                    Id = "q1",
                    QuestionType = QuestionType.SingleChoice,
                    Content = "Câu 1",
                    Options = new List<LessonQuizOption>
                    {
                        new LessonQuizOption { Id = "A", Text = "Đúng" },
                        new LessonQuizOption { Id = "B", Text = "Sai" }
                    },
                    CorrectOptionIds = new List<string> { "A" }
                },
                new LessonQuizQuestion
                {
                    Id = "q2",
                    QuestionType = QuestionType.MultipleChoice,
                    Content = "Câu 2",
                    Options = new List<LessonQuizOption>
                    {
                        new LessonQuizOption { Id = "A", Text = "1" },
                        new LessonQuizOption { Id = "B", Text = "2" },
                        new LessonQuizOption { Id = "C", Text = "3" }
                    },
                    CorrectOptionIds = new List<string> { "A", "B" }
                }
            };

            // Only Q1 correct -> 5.0/10 < 6.5 -> NeedsReview
            var weakResult = LessonLearningPath.GradeQuiz(questions, new List<LessonQuizAnswerInput>
            {
                new LessonQuizAnswerInput { QuestionId = "q1", SelectedOptionIds = new List<string> { "A" } },
                new LessonQuizAnswerInput { QuestionId = "q2", SelectedOptionIds = new List<string> { "A" } }
            }, 6.5m);

            Assert.That(weakResult.CorrectCount, Is.EqualTo(1));
            Assert.That(weakResult.Score, Is.EqualTo(5m));
            Assert.That(weakResult.IsPassed, Is.False);
            Assert.That(weakResult.NeedsReview, Is.True);

            // Both correct -> 10.0/10 -> Passed
            var passResult = LessonLearningPath.GradeQuiz(questions, new List<LessonQuizAnswerInput>
            {
                new LessonQuizAnswerInput { QuestionId = "q1", SelectedOptionIds = new List<string> { "A" } },
                new LessonQuizAnswerInput { QuestionId = "q2", SelectedOptionIds = new List<string> { "B", "A" } }
            }, 6.5m);

            Assert.That(passResult.CorrectCount, Is.EqualTo(2));
            Assert.That(passResult.Score, Is.EqualTo(10m));
            Assert.That(passResult.IsPassed, Is.True);
        }

        [Test]
        public void EvaluateLessonProgress_SuggestsReviewForWeakQuizOrWeakPracticeAndOrdersNextSteps()
        {
            var weakQuiz = LessonLearningPath.EvaluateLessonProgress(
                LearningStatus.Completed, true, PracticeStatus.Submitted, null, true, 1, 5.0m, 6.5m);
            Assert.That(weakQuiz.NeedsReview, Is.True);
            Assert.That(weakQuiz.RecommendedStep, Is.EqualTo("theory"));

            var nextPractice = LessonLearningPath.EvaluateLessonProgress(
                LearningStatus.Completed, true, null, null, true, 0, null, 6.5m);
            Assert.That(nextPractice.NeedsReview, Is.False);
            Assert.That(nextPractice.RecommendedStep, Is.EqualTo("practice"));

            var nextQuiz = LessonLearningPath.EvaluateLessonProgress(
                LearningStatus.Completed, true, PracticeStatus.Submitted, 8.5m, true, 0, null, 6.5m);
            Assert.That(nextQuiz.NeedsReview, Is.False);
            Assert.That(nextQuiz.RecommendedStep, Is.EqualTo("quiz"));
        }

        [Test]
        public void LessonController_SubmitLessonQuizRequiresPostAndAntiForgery()
        {
            var method = typeof(LessonController).GetMethod(nameof(LessonController.SubmitLessonQuiz));
            Assert.That(method, Is.Not.Null);
            Assert.That(method.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null);
            Assert.That(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);
            Assert.That(typeof(Lesson).GetProperty(nameof(Lesson.PracticeTopicId)), Is.Not.Null);
            Assert.That(typeof(Lesson).GetProperty(nameof(Lesson.QuizQuestionsJson)), Is.Not.Null);
        }

        [TestCase("6.5", true, 6.5)]
        [TestCase("7.5", true, 7.5)]
        [TestCase("7,5", true, 7.5)]
        [TestCase(null, true, 6.5)]
        [TestCase("not-a-score", false, 0)]
        [TestCase("10.5", false, 0)]
        [TestCase("0.5", false, 0)]
        [SetCulture("vi-VN")]
        public void SaveLesson_BindsBrowserPassScoreInVietnameseFormCulture(string score, bool isValid, double expectedScore)
        {
            var form = new NameValueCollection
            {
                { "Id", "" },
                { "Grade", "6" },
                { "OrderIndex", "1" },
                { "Title", "Bài giảng" },
                { "ContentHtml", "<p>Nội dung</p>" },
                { "PracticeTopicId", "" }
            };
            if (score != null)
            {
                form.Add("QuizPassScore", score);
            }

            var context = new ModelBindingContext
            {
                ModelMetadata = ModelMetadataProviders.Current.GetMetadataForType(null, typeof(LessonUpsertViewModel)),
                ModelName = "model",
                FallbackToEmptyPrefix = true,
                ValueProvider = new NameValueCollectionValueProvider(form, CultureInfo.GetCultureInfo("vi-VN"))
            };
            var method = typeof(LessonController).GetMethod(nameof(LessonController.SaveLesson));
            var binder = method.GetParameters()[0].GetCustomAttribute<ModelBinderAttribute>().GetBinder();
            var lesson = (LessonUpsertViewModel)binder.BindModel(new ControllerContext(), context);

            Assert.That(context.ModelState.IsValid, Is.EqualTo(isValid));
            if (isValid)
            {
                Assert.That(lesson.QuizPassScore, Is.EqualTo((decimal)expectedScore));
                Assert.That(lesson.ContentHtml, Is.EqualTo("<p>Nội dung</p>"));
                Assert.That(lesson.PracticeTopicId, Is.Null);
                Assert.That(lesson.Id, Is.Null);
            }
            else
            {
                Assert.That(context.ModelState[nameof(LessonUpsertViewModel.QuizPassScore)].Errors, Is.Not.Empty);
            }
        }
    }
}
