using System;
using System.Collections.Generic;
using System.Linq;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;
using NUnit.Framework;

namespace ItExam.Tests
{
    [TestFixture]
    public class ExamVersionPinningTests
    {
        private const string OptionsV1 = "{\"options\":[{\"id\":\"A\",\"text\":\"Chuột\"},{\"id\":\"B\",\"text\":\"Loa\"},{\"id\":\"C\",\"text\":\"Màn hình\"},{\"id\":\"D\",\"text\":\"Máy in\"}]}";
        private const string OptionsV2 = "{\"options\":[{\"id\":\"A\",\"text\":\"Bàn phím\"},{\"id\":\"B\",\"text\":\"Loa\"},{\"id\":\"C\",\"text\":\"Màn hình\"},{\"id\":\"D\",\"text\":\"Máy in\"}]}";
        private const string KeyA = "{\"selectedId\":\"A\"}";
        private const string KeyB = "{\"selectedId\":\"B\"}";

        private static readonly DateTime Now = new DateTime(2026, 12, 3, 8, 0, 0);

        [Test]
        public void CompletePinnedPracticeRequiresActualPinnedOptionsAndRubricNotJustManualType()
        {
            var q=new Question {Id=123,QuestionType=QuestionType.CloudPractice,
                ContentHtml="<p>QA practice</p>",OptionsJson="{\"appType\":1,\"templateFileId\":null}",
                AnswerKeyJson="{\"rubric\":\"Synthetic\"}"};
            var answer=ExamWorkflowService.NewPinnedAnswer(1,new ExamQuestion {QuestionId=q.Id,Question=q,Score=3m},DateTime.Now);
            Assert.That(ExamWorkflowService.HasCompletePinnedPaper(new[]{answer}),Is.True);
            answer.OptionsJsonAtStart=null;
            Assert.That(ExamWorkflowService.HasCompletePinnedPaper(new[]{answer}),Is.False);
            answer.OptionsJsonAtStart="{\"appType\":999,\"templateFileId\":null}";
            Assert.That(ExamWorkflowService.HasCompletePinnedPaper(new[]{answer}),Is.False);
            answer.OptionsJsonAtStart=q.OptionsJson;
            answer.AnswerKeyJsonAtStart=null;
            Assert.That(ExamWorkflowService.HasCompletePinnedPaper(new[]{answer}),Is.False);
            answer.AnswerKeyJsonAtStart=q.AnswerKeyJson;
            Assert.That(ExamWorkflowService.HasCompletePinnedPaper(new[]{answer}),Is.True);
        }

        [Test]
        public void PinnedOrdinarySubmitFastPathRequiresEveryQuestionTypeAndMaximum()
        {
            var ordinary = ExamWorkflowService.NewPinnedAnswer(10, ExamQuestionV1(), Now);
            var missingType = ExamWorkflowService.NewPinnedAnswer(10, ExamQuestionV1(), Now);
            missingType.QuestionTypeAtStart = null;
            var missingMax = ExamWorkflowService.NewPinnedAnswer(10, ExamQuestionV1(), Now);
            missingMax.MaxScoreAtStart = null;
            var practice = ExamWorkflowService.NewPinnedAnswer(10, ExamQuestionV1(), Now);
            practice.QuestionTypeAtStart = QuestionType.CloudPractice;
            var invalid = ExamWorkflowService.NewPinnedAnswer(10, ExamQuestionV1(), Now);
            invalid.QuestionTypeAtStart = (QuestionType)int.MaxValue;

            Assert.That(ExamWorkflowService.CanGradeOrdinarySubmissionFromPinnedAnswers(new[] { ordinary }), Is.True);
            Assert.That(ExamWorkflowService.CanGradeOrdinarySubmissionFromPinnedAnswers(new ExamAttemptAnswer[0]), Is.False);
            Assert.That(ExamWorkflowService.CanGradeOrdinarySubmissionFromPinnedAnswers(null), Is.False);
            foreach (var fallback in new[] { missingType, missingMax, practice, invalid, null })
                Assert.That(ExamWorkflowService.CanGradeOrdinarySubmissionFromPinnedAnswers(new[] { ordinary, fallback }), Is.False);
        }

        [Test]
        public void PinnedOrdinaryGradeIsIdenticalWhenCurrentExamQuestionIsNotLoaded()
        {
            var eq = ExamQuestionV1();
            var prior = ExamWorkflowService.NewPinnedAnswer(10, eq, Now);
            var fast = ExamWorkflowService.NewPinnedAnswer(11, eq, Now);
            prior.StudentAnswerJson = fast.StudentAnswerJson = KeyA;
            EditToV2(eq);
            // Current practice classification is deliberately preserved even if a teacher changes the live type.
            eq.Question.QuestionType = QuestionType.CloudPractice;
            var strategies = new QuestionStrategyFactory();
            var expected = ExamWorkflowService.GradeAnswer(prior, eq, true, strategies);
            var actual = ExamWorkflowService.GradeAnswer(fast, null, true, strategies);
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(actual, Is.EqualTo(2m));
            Assert.That(fast.IsCorrect, Is.EqualTo(prior.IsCorrect));
            Assert.That(fast.EarnedScore, Is.EqualTo(prior.EarnedScore));
            Assert.That(fast.RequiresManualGrading, Is.EqualTo(prior.RequiresManualGrading));
        }

        [Test]
        public void TeacherEditMidExamDoesNotChangeHowStartedAttemptIsGraded()
        {
            var eq = ExamQuestionV1();
            var answer = ExamWorkflowService.NewPinnedAnswer(10, eq, Now);
            answer.StudentAnswerJson = KeyA;

            EditToV2(eq);

            decimal earned = ExamWorkflowService.GradeAnswer(answer, eq, false, new QuestionStrategyFactory());

            Assert.That(earned, Is.EqualTo(2m));
            Assert.That(answer.IsCorrect, Is.True);
            Assert.That(answer.EarnedScore, Is.EqualTo(2m));
        }

        [Test]
        public void AttemptStartedAfterEditIsGradedByNewVersion()
        {
            var eq = ExamQuestionV1();
            EditToV2(eq);
            var answer = ExamWorkflowService.NewPinnedAnswer(11, eq, Now);
            answer.StudentAnswerJson = KeyA;

            decimal earned = ExamWorkflowService.GradeAnswer(answer, eq, false, new QuestionStrategyFactory());

            Assert.That(earned, Is.EqualTo(0m));
            Assert.That(answer.IsCorrect, Is.False);
            Assert.That(answer.MaxScoreAtStart, Is.EqualTo(5m));
            Assert.That(answer.AnswerKeyJsonAtStart, Is.EqualTo(KeyB));
        }

        [Test]
        public void TwentyUpdatedHalfPointQuestionsGradeToTenWithoutChangingStartedAttempts()
        {
            var links = Enumerable.Range(1, 20).Select(id =>
            {
                var link = ExamQuestionV1();
                link.Question.Id = link.QuestionId = id;
                return link;
            }).ToArray();
            var started = links.Select(link => ExamWorkflowService.NewPinnedAnswer(10, link, Now)).ToArray();

            foreach (var link in links)
                link.Score = 0.5m;

            var newer = links.Select(link => ExamWorkflowService.NewPinnedAnswer(11, link, Now.AddMinutes(1))).ToArray();
            var strategies = new QuestionStrategyFactory();
            decimal startedTotal = 0m, newerTotal = 0m;
            for (int i = 0; i < links.Length; i++)
            {
                started[i].StudentAnswerJson = newer[i].StudentAnswerJson = KeyA;
                startedTotal += ExamWorkflowService.GradeAnswer(started[i], links[i], false, strategies);
                newerTotal += ExamWorkflowService.GradeAnswer(newer[i], links[i], false, strategies);
            }

            Assert.That(startedTotal, Is.EqualTo(40m));
            Assert.That(newerTotal, Is.EqualTo(10m));
        }

        [Test]
        public void PinnedQuestionRemovedFromExamIsStillGraded()
        {
            var eq = ExamQuestionV1();
            var answer = ExamWorkflowService.NewPinnedAnswer(10, eq, Now);
            answer.StudentAnswerJson = KeyA;

            decimal earned = ExamWorkflowService.GradeAnswer(answer, null, false, new QuestionStrategyFactory());

            Assert.That(earned, Is.EqualTo(2m));
        }

        [Test]
        public void AttemptWithoutSnapshotKeepsGradingByCurrentQuestion()
        {
            var eq = ExamQuestionV1();
            var legacy = new ExamAttemptAnswer { AttemptId = 9, QuestionId = eq.QuestionId, MaxScoreAtStart = 2m, StudentAnswerJson = KeyA };
            EditToV2(eq);

            decimal earned = ExamWorkflowService.GradeAnswer(legacy, eq, false, new QuestionStrategyFactory());

            Assert.That(ExamWorkflowService.HasPinnedQuestion(legacy), Is.False);
            Assert.That(earned, Is.EqualTo(0m));
        }

        [Test]
        public void ActivePaperShowsPinnedVersionAfterEdit()
        {
            var eq = ExamQuestionV1();
            var attempt = Attempt(eq);
            EditToV2(eq);

            var paper = ExamWorkflowService.BuildExamPaperViewModel(eq.Exam, attempt, new List<ExamQuestion> { eq }, new QuestionStrategyFactory());

            var shown = paper.Questions.Single();
            Assert.That(shown.ContentHtml, Is.EqualTo("<p>Thiết bị nào là thiết bị vào?</p>"));
            Assert.That(shown.ClientOptionsJson, Is.EqualTo(OptionsV1));
            Assert.That(shown.MaxScore, Is.EqualTo(2m));
        }

        [Test]
        public void SubmittedResultShowsPinnedVersionAfterEdit()
        {
            var eq = ExamQuestionV1();
            var attempt = Attempt(eq);
            var answer = attempt.Answers.Single();
            answer.StudentAnswerJson = KeyA;
            ExamWorkflowService.GradeAnswer(answer, eq, false, new QuestionStrategyFactory());
            attempt.Status = ExamAttemptStatus.Submitted;
            attempt.TotalScore = answer.EarnedScore;
            EditToV2(eq);

            var review = ExamWorkflowService.BuildAttemptResult(attempt).QuestionReviews.Single();

            Assert.That(review.ContentHtml, Is.EqualTo("<p>Thiết bị nào là thiết bị vào?</p>"));
            Assert.That(review.OptionsJson, Is.EqualTo(OptionsV1));
            Assert.That(review.AnswerKeyJson, Is.EqualTo(KeyA));
            Assert.That(review.ExplanationHtml, Is.EqualTo("Chuột là thiết bị vào."));
            Assert.That(review.IsCorrect, Is.True);
            Assert.That(review.EarnedScore, Is.EqualTo(2m));
        }

        [Test]
        public void ResultProjectionWithholdsUnpinnedContentOnlyForStudentAndRedactsPracticeKeysForBoth()
        {
            var eq = ExamQuestionV1();
            var attempt = Attempt(eq);
            var practice = attempt.Answers.Single();
            practice.Id = 2;
            practice.QuestionTypeAtStart = QuestionType.CloudPractice;
            practice.RequiresManualGrading = true;
            practice.TeacherFeedback = "Practice feedback";
            attempt.Answers.Add(new ExamAttemptAnswer
            {
                Id = 1, QuestionId = 999, Question = eq.Question, StudentAnswerJson = KeyB,
                MaxScoreAtStart = 3m, IsCorrect = true, EarnedScore = 3m
            });
            EditToV2(eq);

            foreach (var role in new[] { UserRole.Student, UserRole.Teacher })
            {
                var result = ExamWorkflowService.BuildAttemptResult(attempt, new UserSessionModel { Role = role });
                var legacyReview = result.QuestionReviews[0];
                Assert.That(legacyReview.DisplayOrder, Is.EqualTo(1));
                Assert.That(legacyReview.HistoricalContentUnavailable, Is.EqualTo(role == UserRole.Student));
                if (role == UserRole.Student)
                {
                    Assert.That(legacyReview.ContentHtml, Is.Null);
                    Assert.That(legacyReview.OptionsJson, Is.Null);
                    Assert.That(legacyReview.AnswerKeyJson, Is.Null);
                    Assert.That(legacyReview.ExplanationHtml, Is.Null);
                }
                else
                {
                    Assert.That(legacyReview.OptionsJson, Is.EqualTo(OptionsV2));
                    Assert.That(legacyReview.AnswerKeyJson, Is.EqualTo(KeyB));
                }
                Assert.That(legacyReview.StudentAnswerJson, Is.EqualTo(KeyB));
                Assert.That(legacyReview.EarnedScore, Is.EqualTo(3m));

                var practiceReview = result.QuestionReviews[1];
                Assert.That(practiceReview.DisplayOrder, Is.EqualTo(2));
                Assert.That(practiceReview.QuestionType, Is.EqualTo(QuestionType.CloudPractice));
                Assert.That(practiceReview.OptionsJson, Is.Null);
                Assert.That(practiceReview.AnswerKeyJson, Is.Null);
                Assert.That(practiceReview.TeacherFeedback, Is.EqualTo("Practice feedback"));
                Assert.That(result.PendingManualCount, Is.EqualTo(1));
                Assert.That(result.MaxPossibleScore, Is.EqualTo(5m));
            }
        }

        [Test]
        public void PracticeQuestionKeepsPinnedWorkspaceOptions()
        {
            var practice = new Question
            {
                Id = 7, QuestionType = QuestionType.CloudPractice, ScoringRule = QuestionScoringRule.AllOrNothing,
                ContentHtml = "<p>Soạn văn bản</p>", OptionsJson = "{\"appType\":1}", AnswerKeyJson = "{}"
            };
            var answer = ExamWorkflowService.NewPinnedAnswer(10, new ExamQuestion { QuestionId = 7, Question = practice, Score = 3m }, Now);
            answer.Question = practice;
            practice.OptionsJson = "{\"appType\":2}";

            var pinned = ExamWorkflowService.PinnedQuestion(answer);

            Assert.That(pinned.QuestionType, Is.EqualTo(QuestionType.CloudPractice));
            Assert.That(pinned.OptionsJson, Is.EqualTo("{\"appType\":1}"));
        }

        [Test]
        public void NewAttemptUsesReplacementStarterWhileCurrentAttemptKeepsItsStarter()
        {
            const string previous = "{\"appType\":1,\"templateFileId\":\"previous-drive-id\"}";
            const string replacement = "{\"appType\":1,\"templateFileId\":\"replacement-drive-id\"}";
            var eq = new ExamQuestion { QuestionId = 7, Question = new Question
                { Id = 7, QuestionType = QuestionType.CloudPractice, OptionsJson = previous } };
            var first = ExamWorkflowService.NewPinnedAnswer(10, eq, Now);
            eq.Question.OptionsJson = replacement;
            var second = ExamWorkflowService.NewPinnedAnswer(11, eq, Now.AddMinutes(1));

            Assert.That(ExamWorkflowService.PinnedQuestion(first, eq.Question).OptionsJson, Is.EqualTo(previous));
            Assert.That(ExamWorkflowService.PinnedQuestion(second, eq.Question).OptionsJson, Is.EqualTo(replacement));
        }

        [Test]
        public void StartingPracticePinsTemplatePromptAndRubricFromTheSameRevision()
        {
            var oldQuestion = new Question { Id = 7, QuestionType = QuestionType.CloudPractice, ContentHtml = "Old prompt",
                OptionsJson = "{\"appType\":1,\"templateFileId\":\"previous-drive-id\"}", AnswerKeyJson = "{\"rubric\":\"Old rubric\"}" };
            var latest = new Question { Id = 7, QuestionType = QuestionType.CloudPractice, ContentHtml = "New prompt",
                OptionsJson = "{\"appType\":1,\"templateFileId\":\"replacement-drive-id\"}", AnswerKeyJson = "{\"rubric\":\"New rubric\"}" };
            var selected = new ExamQuestion { QuestionId = 7, Question = oldQuestion, Score = 3m };
            var previous = ExamWorkflowService.NewPinnedAnswer(10, selected, Now);

            ExamWorkflowService.RefreshPracticeQuestionSnapshots(new[] { selected }, new Dictionary<int, Question> { { 7, latest } });
            var current = ExamWorkflowService.NewPinnedAnswer(11, selected, Now.AddMinutes(1));

            Assert.That(previous.ContentHtmlAtStart, Is.EqualTo(oldQuestion.ContentHtml));
            Assert.That(previous.OptionsJsonAtStart, Is.EqualTo(oldQuestion.OptionsJson));
            Assert.That(previous.AnswerKeyJsonAtStart, Is.EqualTo(oldQuestion.AnswerKeyJson));
            Assert.That(current.ContentHtmlAtStart, Is.EqualTo(latest.ContentHtml));
            Assert.That(current.OptionsJsonAtStart, Is.EqualTo(latest.OptionsJson));
            Assert.That(current.AnswerKeyJsonAtStart, Is.EqualTo(latest.AnswerKeyJson));
            Assert.That(current.MaxScoreAtStart, Is.EqualTo(3m));
        }

        [Test]
        public void QuestionReportShowsVersionTheStudentSaw()
        {
            var eq = ExamQuestionV1();
            var pinned = ExamWorkflowService.NewPinnedAnswer(10, eq, Now);
            EditToV2(eq);
            var report = new QuestionIssueReport { Id = 1, SchoolId = 1, QuestionId = eq.QuestionId, AttemptId = 10, Question = eq.Question };

            var item = QuestionIssueReportService.MapReportItem(report, null, pinned);

            Assert.That(item.QuestionSnippet, Is.EqualTo("Thiết bị nào là thiết bị vào?"));
            Assert.That(QuestionIssueReportService.MapReportItem(report, null).QuestionSnippet, Does.Contain("bản sửa"));
        }

        [Test]
        public void HiddenResultReturnsOnlyReceiptForStudentAndPreservesTeacherReview()
        {
            var attempt = Attempt(ExamQuestionV1());
            attempt.Exam.AllowStudentViewResult = false;
            attempt.Status = ExamAttemptStatus.Submitted;
            attempt.SubmitTime = Now;
            attempt.TotalScore = 2m;
            attempt.TeacherFeedback = "Không công bố";
            var student = new UserSessionModel { Role = UserRole.Student };

            var hidden = ExamWorkflowService.BuildAttemptResult(attempt, student);
            Assert.That(hidden.ReceiptOnly, Is.True);
            Assert.That(hidden.ResultWithheld, Is.True);
            Assert.That(hidden.AttemptId, Is.EqualTo(attempt.Id));
            Assert.That(hidden.SubmittedAt, Is.EqualTo(Now));
            Assert.That(hidden.TotalScore, Is.Zero);
            Assert.That(hidden.MaxPossibleScore, Is.Null);
            Assert.That(hidden.TeacherFeedback, Is.Null);
            Assert.That(hidden.QuestionReviews, Is.Empty);
            Assert.That(hidden.FocusEvents, Is.Empty);

            var teacherView = ExamWorkflowService.BuildAttemptResult(attempt,
                new UserSessionModel { Role = UserRole.Teacher });
            Assert.That(teacherView.ReceiptOnly, Is.False);
            Assert.That(teacherView.TotalScore, Is.EqualTo(2m));
            Assert.That(teacherView.QuestionReviews.Single().AnswerKeyJson, Is.EqualTo(KeyA));

            attempt.Exam.AllowStudentViewResult = true;
            var disclosed = ExamWorkflowService.BuildAttemptResult(attempt, student);
            Assert.That(disclosed.ReceiptOnly, Is.False);
            Assert.That(disclosed.TotalScore, Is.EqualTo(2m));
            Assert.That(disclosed.QuestionReviews.Single().AnswerKeyJson, Is.EqualTo(KeyA));
        }

        private static ExamQuestion ExamQuestionV1()
        {
            var exam = new Exam { Id = 3, Title = "Kiểm tra 15 phút", ShuffleOptions = false, IsPublished = true, AllowStudentViewResult = true };
            var question = new Question
            {
                Id = 5,
                QuestionType = QuestionType.SingleChoice,
                ScoringRule = QuestionScoringRule.AllOrNothing,
                ContentHtml = "<p>Thiết bị nào là thiết bị vào?</p>",
                OptionsJson = OptionsV1,
                AnswerKeyJson = KeyA,
                ExplanationHtml = "Chuột là thiết bị vào."
            };
            return new ExamQuestion { ExamId = exam.Id, Exam = exam, QuestionId = question.Id, Question = question, Score = 2m };
        }

        private static void EditToV2(ExamQuestion eq)
        {
            eq.Question.ContentHtml = "<p>Thiết bị nào là thiết bị vào (bản sửa)?</p>";
            eq.Question.OptionsJson = OptionsV2;
            eq.Question.AnswerKeyJson = KeyB;
            eq.Question.ExplanationHtml = "Đã sửa đáp án.";
            eq.Score = 5m;
        }

        private static ExamAttempt Attempt(ExamQuestion eq)
        {
            var answer = ExamWorkflowService.NewPinnedAnswer(10, eq, Now);
            answer.Question = eq.Question;
            var attempt = new ExamAttempt { Id = 10, ExamId = eq.ExamId, Exam = eq.Exam, StudentId = 1, StartTime = Now, ExpiresAt = Now.AddMinutes(15) };
            attempt.Answers.Add(answer);
            answer.Attempt = attempt;
            return attempt;
        }
    }
}
