using System;
using System.Collections.Generic;
using System.Linq;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Exams;
using NUnit.Framework;

namespace ItExam.Tests
{
    [TestFixture]
    public class ExamMatrixTests
    {
        [TestCase("{}")]
        [TestCase("[]")]
        [TestCase("null")]
        [TestCase("{\"1\":0}")]
        [TestCase("{\"1\":-1}")]
        [TestCase("{\"1\":1.5}")]
        [TestCase("{\"1\":\"1\"}")]
        [TestCase("{\"1\":2147483648}")]
        [TestCase("{\"6\":2}")]
        [TestCase("{\"1\":1,\"1\":2}")]
        public void InvalidMatricesAreRejected(string json)
        {
            Assert.That(ExamQuestionMatrix.TryParse(json, out _), Is.False);
        }

        [Test]
        public void ZeroCountSurvivesNormalizationAndReopen()
        {
            Assert.That(ExamQuestionMatrix.TryParse("{\"3\":1,\"1\":2,\"2\":0}", out var counts), Is.True);
            var saved = ExamQuestionMatrix.Serialize(counts);
            Assert.That(saved, Is.EqualTo("{\"1\":2,\"2\":0,\"3\":1}"));
            Assert.That(ExamQuestionMatrix.TryParse(saved, out var reopened), Is.True);
            Assert.That(reopened[QuestionType.MultipleChoice], Is.Zero);
        }

        [Test]
        public void DrawUsesFixedTypeOrderAndDoesNotRepeatQuestions()
        {
            var exam = new Exam { QuestionMatrixJson = "{\"3\":1,\"1\":2,\"2\":0}", ShuffleQuestions = false };
            var draw = ExamWorkflowService.BuildAttemptQuestionList(exam, Pool());
            Assert.That(draw.Select(pick => pick.Question.QuestionType), Is.EqualTo(new[]
            {
                QuestionType.SingleChoice, QuestionType.SingleChoice, QuestionType.TrueFalseCluster
            }));
            Assert.That(draw.Select(pick => pick.QuestionId).Distinct().Count(), Is.EqualTo(3));
        }

        [Test]
        public void NoMatrixPreservesLegacyPoolOrderWhenShuffleIsDisabled()
        {
            var pool = Pool();
            Assert.That(ExamWorkflowService.BuildAttemptQuestionList(new Exam { ShuffleQuestions = false }, pool),
                Is.EqualTo(pool));
        }

        [Test]
        public void EffectiveDrawDoesNotExceedAvailableQuestionsPerType()
        {
            const string json = "{\"1\":2,\"2\":0,\"3\":1}";
            var pool = Pool();
            Assert.That(ExamQuestionMatrix.GetEffectiveCount(json, pool.Count, pool.Select(pick => pick.Question.QuestionType)),
                Is.EqualTo(3));
            var available = pool.Take(3).ToList();
            Assert.That(ExamQuestionMatrix.GetEffectiveCount(json, pool.Count, available.Select(pick => pick.Question.QuestionType)),
                Is.EqualTo(2));
            Assert.That(ExamQuestionMatrix.GetEffectiveCount(null, pool.Count, new QuestionType[0]), Is.EqualTo(5));
        }

        [TestCase("{\"1\":2,\"3\":1}", 2, true)]
        [TestCase("{\"1\":2,\"3\":1}", 3, false)]
        [TestCase("{\"1\":0,\"3\":1}", 1, false)]
        [TestCase(null, 1, false)]
        public void RetypingAQuestionCannotLeaveItsExistingMatrixShort(string matrix, int available, bool blocked)
        {
            Assert.That(ExamQuestionMatrix.LosingQuestionBreaksQuota(matrix, QuestionType.SingleChoice, available),
                Is.EqualTo(blocked));
        }

        [Test]
        public void RetainedMatrixCountsUseTheCurrentQuestionTypes()
        {
            const string matrix = "{\"1\":1}";
            var loadedQuestion = new Question { Id = 1, IsActive = true, QuestionType = QuestionType.SingleChoice };
            var currentQuestions = new[]
            {
                new Question { Id = 1, IsActive = true, QuestionType = QuestionType.TrueFalseCluster },
                new Question { Id = 2, IsActive = false, QuestionType = QuestionType.SingleChoice },
                new Question { Id = 3, IsActive = true, QuestionType = QuestionType.SingleChoice }
            }.AsQueryable();
            var currentTypes = TeacherExamManageService.ActiveQuestionTypes(currentQuestions, new List<int> { 1, 2 });

            Assert.That(ExamQuestionMatrix.GetEffectiveCount(matrix, 2, new[] { loadedQuestion.QuestionType }), Is.EqualTo(1));
            Assert.That(currentTypes, Is.EqualTo(new[] { QuestionType.TrueFalseCluster }));
            Assert.That(ExamQuestionMatrix.GetEffectiveCount(matrix, 2, currentTypes), Is.Zero);
        }

        [Test]
        public void AttemptTotalsUseOnlyTheDrawnQuestions()
        {
            var exam = new Exam { QuestionMatrixJson = "{\"1\":2,\"3\":1}" };
            var draw = ExamWorkflowService.BuildAttemptQuestionList(exam, Pool());
            var attempt = new ExamAttempt
            {
                Exam = exam,
                Answers = draw.Select(pick => new ExamAttemptAnswer
                {
                    Question = pick.Question,
                    MaxScoreAtStart = pick.Score,
                    IsCorrect = pick.Question.QuestionType == QuestionType.TrueFalseCluster
                }).ToList()
            };

            var result = ExamWorkflowService.BuildAttemptResult(attempt);

            Assert.That(result.TotalQuestions, Is.EqualTo(3));
            Assert.That(result.MaxPossibleScore, Is.EqualTo(2.0m));
            Assert.That(result.FullyCorrectCount, Is.EqualTo(1));
        }

        [TestCase(ExamAttemptStatus.Doing, false)]
        [TestCase(ExamAttemptStatus.Submitted, true)]
        [TestCase(ExamAttemptStatus.TimeoutSubmitted, true)]
        public void OnlyFinalizedAttemptsCanShowReviews(ExamAttemptStatus status, bool canReview)
        {
            Assert.That(ExamWorkflowService.CanReviewAttempt(status), Is.EqualTo(canReview));
        }

        [TestCase(7, 7, true)]
        [TestCase(7, 8, false)]
        [TestCase(null, 8, false)]
        [TestCase(7, null, false)]
        [TestCase(null, null, false)]
        public void StudentDetailRequiresAnOwnedSchool(int? viewerSchool, int? examSchool, bool allowed)
        {
            var student = new UserSessionModel { Role = UserRole.Student, SchoolId = viewerSchool };
            Assert.That(AccessScopeService.CanAccessExamSchool(student, examSchool), Is.EqualTo(allowed));
        }

        [TestCase(7, 42, ExamAttemptStatus.Submitted, true, true)]
        [TestCase(null, 42, ExamAttemptStatus.TimeoutSubmitted, true, false)]
        [TestCase(8, 42, ExamAttemptStatus.Submitted, true, false)]
        [TestCase(null, 42, ExamAttemptStatus.Doing, false, false)]
        [TestCase(7, 43, ExamAttemptStatus.Submitted, false, false)]
        [TestCase(null, 43, ExamAttemptStatus.Submitted, false, false)]
        public void StudentResultRequiresOwnershipAndFinalizationWithDetailOnlyForSameSchool(
            int? examSchool, int attemptStudentId, ExamAttemptStatus status, bool allowed, bool detailed)
        {
            var student = new UserSessionModel { UserId = 42, Role = UserRole.Student, SchoolId = 7 };
            var attempt = new ExamAttempt
            {
                Exam = new Exam { Id = 19, SchoolId = examSchool, Title = "Private exam" },
                ExamId = 19, StudentId = attemptStudentId, Status = status,
                Id = 11, TotalScore = 6, SubmitTime = new DateTime(2026, 11, 25, 10, 0, 0)
            };
            attempt.Answers.Add(new ExamAttemptAnswer { StudentAnswerJson = "private" });
            var visible = ExamWorkflowService.StudentFinalizedAttempts(new[] { attempt }.AsQueryable(), student);

            Assert.That(visible.Any(), Is.EqualTo(allowed));
            Assert.That(visible.Any(a => AccessScopeService.CanAccessExamSchool(student, a.Exam.SchoolId)), Is.EqualTo(detailed));
            if (allowed && !detailed)
            {
                var receipt = ExamWorkflowService.BuildReceiptOnly(attempt);
                Assert.That(receipt.ReceiptOnly, Is.True);
                Assert.That(receipt.ExamId, Is.Zero);
                Assert.That(receipt.ExamTitle, Is.Not.EqualTo(attempt.Exam.Title));
                Assert.That(receipt.QuestionReviews, Is.Empty);
                Assert.That(receipt.TotalScore, Is.EqualTo(attempt.TotalScore));
                Assert.That(receipt.SubmittedAt, Is.EqualTo(attempt.SubmitTime));
                Assert.That(receipt.Status, Is.EqualTo(attempt.Status));
            }
        }

        [Test]
        public void NewAnswerVersionMatchesSqlDateTimeRoundTrip()
        {
            var second = new DateTime(2026, 11, 25, 4, 0, 0);
            var created = new ExamAttemptAnswer { UpdatedAt = second.AddTicks(40001) };
            var persisted = new ExamAttemptAnswer { UpdatedAt = second.AddMilliseconds(3) };
            var edited = new ExamAttemptAnswer { UpdatedAt = second.AddMilliseconds(7) };

            Assert.That(ExamWorkflowService.AnswerVersion(created), Is.EqualTo(ExamWorkflowService.AnswerVersion(persisted)));
            Assert.That(ExamWorkflowService.AnswerVersion(edited), Is.Not.EqualTo(ExamWorkflowService.AnswerVersion(persisted)));
        }

        [TestCase(ExamAttemptStatus.Doing, 0, true)]
        [TestCase(ExamAttemptStatus.Doing, 30, true)]
        [TestCase(ExamAttemptStatus.Doing, 31, false)]
        [TestCase(ExamAttemptStatus.Submitted, -1, false)]
        [TestCase(ExamAttemptStatus.TimeoutSubmitted, -1, false)]
        public void AnswersAreOnlyAcceptedForOpenAttemptsWithinGrace(ExamAttemptStatus status, int secondsPastExpiry, bool allowed)
        {
            var attempt = new ExamAttempt { Status = status, ExpiresAt = new DateTime(2025, 1, 1) };
            Assert.That(ExamWorkflowService.AcceptsAnswers(attempt, attempt.ExpiresAt.AddSeconds(secondsPastExpiry)), Is.EqualTo(allowed));
        }

        [TestCase(-1001, 2)]
        [TestCase(-1, 1)]
        [TestCase(0, 0)]
        [TestCase(1, 0)]
        public void ServerCountdownRoundsUpAndStopsAtExpiry(int millisecondsPastExpiry, int secondsRemaining)
        {
            var expiry = new DateTime(2025, 1, 1);
            Assert.That(ExamWorkflowService.RemainingSeconds(expiry, expiry.AddMilliseconds(millisecondsPastExpiry)),
                Is.EqualTo(secondsRemaining));
        }

        [TestCase(-1, false)]
        [TestCase(0, true)]
        [TestCase(1, true)]
        public void AutomaticSubmissionRequiresTheServerDeadline(int secondsPastExpiry, bool expired)
        {
            var attempt = new ExamAttempt { ExpiresAt = new DateTime(2025, 1, 1) };
            Assert.That(ExamWorkflowService.HasExpired(attempt, attempt.ExpiresAt.AddSeconds(secondsPastExpiry)), Is.EqualTo(expired));
        }

        [TestCase(ExamAttemptStatus.Submitted)]
        [TestCase(ExamAttemptStatus.TimeoutSubmitted)]
        public void SubmissionReceiptUsesPersistedTimeAndType(ExamAttemptStatus status)
        {
            var time = new DateTime(2025, 1, 1, 10, 30, 45);
            var result = ExamWorkflowService.BuildAttemptResult(new ExamAttempt { SubmitTime = time, Status = status });
            Assert.That(result.SubmittedAt, Is.EqualTo(time));
            Assert.That(result.Status, Is.EqualTo(status));
        }

        [Test]
        public void AttemptReviewKeepsTheRemovedQuestionAndItsOriginalMaximum()
        {
            var retained = new Question { Id = 1 };
            var removed = new Question { Id = 2 };
            var answers = new[]
            {
                new ExamAttemptAnswer { Id = 10, QuestionId = 1, Question = retained, MaxScoreAtStart = 1m, EarnedScore = 1m },
                new ExamAttemptAnswer { Id = 11, QuestionId = 2, Question = removed, MaxScoreAtStart = 1m, EarnedScore = 0.5m }
            };
            var editedExam = new Exam();
            editedExam.ExamQuestions.Add(new ExamQuestion { QuestionId = 1, Question = retained, Score = 0.5m });
            editedExam.ExamQuestions.Add(new ExamQuestion { QuestionId = 3, Question = new Question { Id = 3 }, Score = 1m });
            var attempt = new ExamAttempt
            {
                Exam = editedExam,
                Answers = answers,
                TotalScore = 1.5m,
                Status = ExamAttemptStatus.Submitted
            };

            var result = ExamWorkflowService.BuildAttemptResult(attempt);

            Assert.That(result.QuestionReviews.Select(review => review.QuestionId), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(result.TotalQuestions, Is.EqualTo(2));
            Assert.That(result.MaxPossibleScore, Is.EqualTo(2m));
            Assert.That(result.TotalScore, Is.LessThanOrEqualTo(result.MaxPossibleScore.Value));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EditedLegacyExamShowsStoredGradesWithoutGuessingMaxima(bool loweredQuestionHasSnapshot)
        {
            var raised = new Question { Id = 1 };
            var lowered = new Question { Id = 2 };
            var removed = new Question { Id = 3 };
            var exam = new Exam();
            var raisedPick = new ExamQuestion { QuestionId = 1, Question = raised, Score = 1m };
            var loweredPick = new ExamQuestion { QuestionId = 2, Question = lowered, Score = 2m };
            var removedPick = new ExamQuestion { QuestionId = 3, Question = removed, Score = 0.5m };
            exam.ExamQuestions.Add(raisedPick);
            exam.ExamQuestions.Add(loweredPick);
            exam.ExamQuestions.Add(removedPick);
            var answers = new[]
            {
                new ExamAttemptAnswer { Id = 10, QuestionId = 1, Question = raised, IsCorrect = true, EarnedScore = 1m },
                new ExamAttemptAnswer { Id = 11, QuestionId = 2, Question = lowered, EarnedScore = 1.5m,
                    MaxScoreAtStart = loweredQuestionHasSnapshot ? loweredPick.Score : (decimal?)null },
                new ExamAttemptAnswer { Id = 12, QuestionId = 3, Question = removed, EarnedScore = 0.25m }
            };
            var attempt = new ExamAttempt
            {
                Exam = exam,
                Answers = answers,
                Status = ExamAttemptStatus.Submitted,
                TotalScore = 2.75m
            };
            raisedPick.Score = 2m;
            loweredPick.Score = 0.5m;
            exam.ExamQuestions.Remove(removedPick);
            exam.ExamQuestions.Add(new ExamQuestion { QuestionId = 4, Question = new Question { Id = 4 }, Score = 1m });

            var result = ExamWorkflowService.BuildAttemptResult(attempt);

            Assert.That(result.QuestionReviews.Select(review => review.QuestionId), Is.EqualTo(new[] { 1, 2, 3 }));
            Assert.That(result.QuestionReviews.Select(review => review.MaxScore),
                Is.EqualTo(new decimal?[] { null, loweredQuestionHasSnapshot ? 2m : (decimal?)null, null }));
            Assert.That(result.MaxPossibleScore, Is.Null);
            Assert.That(result.QuestionReviews.Select(review => review.EarnedScore), Is.EqualTo(new[] { 1m, 1.5m, 0.25m }));
            Assert.That(answers.Select(answer => answer.EarnedScore), Is.EqualTo(new[] { 1m, 1.5m, 0.25m }));
            Assert.That(result.TotalScore, Is.EqualTo(2.75m));
            Assert.That(attempt.TotalScore, Is.EqualTo(2.75m));
        }

        private static List<ExamQuestion> Pool()
        {
            var types = new[]
            {
                QuestionType.TrueFalseCluster, QuestionType.SingleChoice, QuestionType.MultipleChoice,
                QuestionType.SingleChoice, QuestionType.SingleChoice
            };
            return types.Select((type, index) => new ExamQuestion
            {
                QuestionId = index + 1,
                Question = new Question { QuestionType = type },
                Score = type == QuestionType.SingleChoice ? 0.5m : 1.0m
            }).ToList();
        }
    }
}
