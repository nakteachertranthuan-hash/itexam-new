using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;
using NUnit.Framework;

namespace ItExam.Tests
{
    [TestFixture]
    public class PracticalGradingQueueTests
    {
        private static readonly DateTime Submitted = new DateTime(2026, 12, 1, 8, 0, 0);

        [Test]
        public void QueueAwaitsExpirySweepBeforeReadingItsFiltersOrAttempts()
        {
            var source = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
                "..", "..", "..", "Services", "Exams", "ExamWorkflowService.cs"));
            const string method = "public async Task<model_Result<PracticalGradingQueueViewModel>> GetPracticalGradingQueueAsync(";
            int start = source.IndexOf(method, StringComparison.Ordinal);
            int firstRead = source.IndexOf("ToListAsync()", start, StringComparison.Ordinal);
            var beforeReads = source.Substring(start, firstRead - start);

            Assert.That(beforeReads, Does.Contain("await FinalizeExpiredAttemptsForExamAsync(examId.Value, currentUser)"));
            Assert.That(beforeReads, Does.Contain("await FinalizeExpiredAttemptsAsync(currentUser)"));
        }

        [Test]
        public void ExamsWithPractice_IncludesCurrentQuestionsAndPinnedReviewableAnswers()
        {
            var current = new Exam { Id = 1 };
            current.ExamQuestions.Add(new ExamQuestion { Question = new Question { QuestionType = QuestionType.CloudPractice } });
            var multipleChoice = new Exam { Id = 2 };
            multipleChoice.ExamQuestions.Add(new ExamQuestion { Question = new Question { QuestionType = QuestionType.SingleChoice } });
            var historical = new Exam { Id = 3 };
            var voidedOnly = new Exam { Id = 4 };
            var attempts = new[] { Attempt(30, 1, 3), Attempt(40, 1, 4, voided: true) };
            var answers = attempts.Select(a => new ExamAttemptAnswer
            {
                AttemptId = a.Id,
                QuestionTypeAtStart = QuestionType.CloudPractice,
                Question = new Question { QuestionType = QuestionType.SingleChoice }
            });

            var exams = ExamWorkflowService.ExamsWithPractice(new[] { current, multipleChoice, historical, voidedOnly }.AsQueryable(),
                ExamWorkflowService.PracticalGradingReviewableAttempts(attempts.AsQueryable()),
                ExamPracticeRules.PracticeAnswers(answers.AsQueryable()));

            Assert.That(exams.Select(e => e.Id), Is.EqualTo(new[] { 1, 3 }));
        }

        [Test]
        public void PendingPracticalAttempts_UsesLatestReviewablePracticalAttemptPerStudentAndExam()
        {
            var attempts = new[]
            {
                Attempt(0, 1, 1), Attempt(1, 1, 1, voided: true), Attempt(2, 1, 1, ExamAttemptStatus.Doing),
                Attempt(3, 2, 1), Attempt(4, 2, 1),
                Attempt(5, 3, 1), Attempt(6, 3, 1, ExamAttemptStatus.TimeoutSubmitted),
                Attempt(7, 2, 2), Attempt(8, 4, 1),
                Attempt(9, 5, 1), Attempt(10, 5, 1)
            };
            attempts[5].SubmitTime = Submitted.AddMinutes(-1);
            attempts[9].SubmitTime = null;
            attempts[10].SubmitTime = null;
            var answers = attempts.Select(a => new ExamAttemptAnswer
            {
                AttemptId = a.Id,
                RequiresManualGrading = a.Id != 8,
                QuestionTypeAtStart = a.Id == 8 ? QuestionType.SingleChoice : QuestionType.CloudPractice,
                ManualGradedAt = a.Id == 4 ? Submitted : (DateTime?)null
            });

            var pending = ExamWorkflowService.PendingPracticalGradingAttempts(
                ExamWorkflowService.PracticalGradingReviewableAttempts(attempts.AsQueryable()),
                ExamPracticeRules.PracticeAnswers(answers.AsQueryable()));

            Assert.That(pending.Select(a => a.Id), Is.EqualTo(new[] { 0, 6, 7, 10 }));
        }

        [Test]
        public void PendingPracticalAttempts_IsEmptyWhenEverythingIsGraded()
        {
            var reviewable = new[] { Attempt(0, 1, 1) }.AsQueryable();
            var answers = new[] { new ExamAttemptAnswer { AttemptId = 0, RequiresManualGrading = true, ManualGradedAt = Submitted } };
            Assert.That(ExamWorkflowService.PendingPracticalGradingAttempts(reviewable,
                ExamPracticeRules.PracticeAnswers(answers.AsQueryable())), Is.Empty);
        }

        [Test]
        public void QuestionsForReview_ContainsOnlyPracticeQuestionsInPracticalModeAndKeepsOriginalOrder()
        {
            var result = new ExamAttemptResultViewModel();
            Assert.That(result.QuestionsForReview(true), Is.Empty);

            result.QuestionReviews.Add(new ExamQuestionReviewViewModel { DisplayOrder = 1, QuestionType = QuestionType.SingleChoice });
            result.QuestionReviews.Add(new ExamQuestionReviewViewModel { DisplayOrder = 2, QuestionType = QuestionType.CloudPractice });
            result.QuestionReviews.Add(new ExamQuestionReviewViewModel { DisplayOrder = 3, RequiresManualGrading = true });

            Assert.That(result.QuestionsForReview(true).Select(q => q.DisplayOrder), Is.EqualTo(new[] { 2, 3 }));
            Assert.That(result.QuestionsForReview(false), Is.EqualTo(result.QuestionReviews));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ResultRouteValues_PreservesQueueSelectionAndOnlySetsModeWhenRequested(bool practiceOnly)
        {
            const string returnUrl = "/TeacherDashboard/PracticalGrading?gradeLevel=10&examId=0&classId=4";
            var route = ExamPracticeNavigationViewModel.ResultRouteValues(0, returnUrl, practiceOnly);
            Assert.That(route["id"], Is.EqualTo(0));
            Assert.That(route["returnUrl"], Is.EqualTo(returnUrl));
            Assert.That(route.ContainsKey("practiceOnly"), Is.EqualTo(practiceOnly));
            if (practiceOnly) Assert.That(route["practiceOnly"], Is.True);
        }

        [Test]
        public async Task GetPracticalGradingQueue_RejectsMissingSessionBeforeQuerying()
        {
            using (var db = new ItExamDbContext())
            {
                var service = new ExamWorkflowService(db, new AuthVerificationService(db, new SessionHelper()),
                    new QuestionStrategyFactory());
                var result = await service.GetPracticalGradingQueueAsync(null, 10, 1, null);
                Assert.That(result.IsSuccess, Is.False);
                Assert.That(result.Data, Is.Null);
            }
        }

        private static ExamAttempt Attempt(int id, int student, int exam, ExamAttemptStatus status = ExamAttemptStatus.Submitted, bool voided = false)
        {
            return new ExamAttempt
            {
                Id = id, StudentId = student, ExamId = exam, Status = status, SubmitTime = Submitted,
                VoidedAtUtc = voided ? Submitted : (DateTime?)null
            };
        }
    }
}
