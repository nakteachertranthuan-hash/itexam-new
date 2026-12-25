using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Exams;
using NUnit.Framework;

namespace ItExam.Tests
{
    [TestFixture]
    public class ExamMatrixTests
    {
        [Test]
        public void CopyPreservesQuestionLinksAndDrawSettingsButStartsAsANewDraft()
        {
            var source = new Exam
            {
                Id = 12,
                Title = "Ôn tập",
                Grade = GradeLevel.Grade7,
                SchoolId = 4,
                SubjectId = 2,
                CreatedByUserId = 10,
                MaxAttempts = 10,
                AccessCode = "practice",
                IsPublished = true,
                AllowStudentViewResult = true,
                ShuffleQuestions = false,
                ShuffleOptions = false,
                QuestionMatrixJson = "{\"1\":1}",
                ExamQuestions = new List<ExamQuestion>
                {
                    new ExamQuestion { ExamId = 12, QuestionId = 42, Score = 0.5m, OrderIndex = 2, Question = new Question { Id = 42 } },
                    new ExamQuestion { ExamId = 12, QuestionId = 9, Score = 1.25m, OrderIndex = 7, Question = new Question { Id = 9 } }
                },
                ExamAttempts = new List<ExamAttempt> { new ExamAttempt { ExamId = 12, TotalScore = 1.25m } }
            };

            var copy = TeacherExamManageService.CreateExamQuestionCopy(source, 11);

            Assert.That(copy.Id, Is.Zero);
            Assert.That(copy.Title, Is.EqualTo("Ôn tập (bản sao)"));
            Assert.That(copy.Grade, Is.EqualTo(source.Grade));
            Assert.That(copy.SchoolId, Is.EqualTo(source.SchoolId));
            Assert.That(copy.SubjectId, Is.EqualTo(source.SubjectId));
            Assert.That(copy.CreatedByUserId, Is.EqualTo(11));
            Assert.That(copy.IsPublished, Is.False);
            Assert.That(copy.AllowStudentViewResult, Is.True);
            Assert.That(new Exam().AllowStudentViewResult, Is.False);
            Assert.That(copy.AccessCode, Is.Null);
            Assert.That(copy.MaxAttempts, Is.EqualTo(1));
            Assert.That(copy.ExamAttempts, Is.Empty);
            Assert.That(copy.QuestionMatrixJson, Is.EqualTo(source.QuestionMatrixJson));
            Assert.That(copy.ShuffleQuestions, Is.False);
            Assert.That(copy.ShuffleOptions, Is.False);
            Assert.That(copy.ExamQuestions.OrderBy(link => link.OrderIndex)
                .Select(link => (link.QuestionId, link.Score, link.OrderIndex)),
                Is.EqualTo(new[] { (42, 0.5m, 2), (9, 1.25m, 7) }));
            Assert.That(copy.ExamQuestions.All(link => link.ExamId == 0 && link.Question == null), Is.True);
            copy.ExamQuestions.First(link => link.QuestionId == 42).Score = 2m;
            Assert.That(source.ExamQuestions.First(link => link.QuestionId == 42).Score, Is.EqualTo(0.5m));
        }

        [TestCase(UserRole.Teacher, 4, 2, true)]
        [TestCase(UserRole.Teacher, 5, 2, false)]
        [TestCase(UserRole.Teacher, 4, 3, false)]
        [TestCase(UserRole.Teacher, null, 2, false)]
        [TestCase(UserRole.Admin, 4, 2, false)]
        [TestCase(UserRole.Admin, null, 2, false)]
        public void CopyUsesTheSameSchoolAndSubjectScopeAsEditing(UserRole role, int? schoolId, int subjectId, bool allowed)
        {
            var exam = new Exam { SchoolId = 4, SubjectId = 2 };
            var user = new UserSessionModel { Role = role, SchoolId = schoolId, SubjectId = subjectId };
            var scope = new AccessScopeService(null);

            Assert.That(TeacherExamManageService.CanEditExam(exam, user, scope), Is.EqualTo(allowed));
        }

        [Test]
        public void DeleteExamRequiresPostAndAntiForgery()
        {
            var action = typeof(TeacherExamController).GetMethod(nameof(TeacherExamController.DeleteExam));

            Assert.That(action.IsDefined(typeof(HttpPostAttribute), false), Is.True);
            Assert.That(action.IsDefined(typeof(ValidateAntiForgeryTokenAttribute), false), Is.True);
        }

        [TestCase(UserRole.Teacher, 5, 2)]
        [TestCase(UserRole.Teacher, 4, 3)]
        [TestCase(UserRole.Teacher, null, 2)]
        [TestCase(UserRole.Admin, 4, 2)]
        [TestCase(UserRole.Admin, null, 2)]
        public async Task DeleteRejectsOutOfScopeUsersBeforeCheckingAttempts(UserRole role, int? schoolId, int subjectId)
        {
            var exam = new Exam { SchoolId = 4, SubjectId = 2 };
            var user = new UserSessionModel { Role = role, SchoolId = schoolId, SubjectId = subjectId };

            var failure = await TeacherExamManageService.GetExamDeletionFailureAsync(exam, user,
                new AccessScopeService(null), () => throw new InvalidOperationException("Out of scope"));

            Assert.That(failure.IsSuccess, Is.False);
            Assert.That(failure.Message, Does.Contain("không có quyền xóa"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task DeleteAllowsAnInScopeExamOnlyWhenItHasNoAttempts(bool hasAttempts)
        {
            var exam = new Exam { SchoolId = 4, SubjectId = 2 };
            var teacher = new UserSessionModel { Role = UserRole.Teacher, SchoolId = 4, SubjectId = 2 };

            var failure = await TeacherExamManageService.GetExamDeletionFailureAsync(exam, teacher,
                new AccessScopeService(null), () => Task.FromResult(hasAttempts));

            if (hasAttempts)
            {
                Assert.That(failure.IsSuccess, Is.False);
                Assert.That(failure.Message, Does.Contain("đã có lượt làm bài"));
            }
            else
            {
                Assert.That(failure, Is.Null);
            }
        }

        [TestCase(4, true)]
        [TestCase(5, false)]
        [TestCase(6, false)]
        [TestCase(null, false)]
        public void CreatingOrCopyingRequiresAnActiveSchool(int? schoolId, bool allowed)
        {
            var schools = new[]
            {
                new School { Id = 4, IsActive = true },
                new School { Id = 5, IsActive = false }
            }.AsQueryable();

            Assert.That(TeacherExamManageService.ActiveExamSchool(schools, schoolId).Any(), Is.EqualTo(allowed));
        }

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
                var receipt = ExamWorkflowService.BuildReceiptOnly(attempt, true);
                Assert.That(receipt.ReceiptOnly, Is.True);
                Assert.That(receipt.ResultWithheld, Is.False);
                Assert.That(receipt.ExamId, Is.Zero);
                Assert.That(receipt.ExamTitle, Is.Not.EqualTo(attempt.Exam.Title));
                Assert.That(receipt.QuestionReviews, Is.Empty);
                Assert.That(receipt.TotalScore, Is.EqualTo(attempt.TotalScore));
                Assert.That(receipt.SubmittedAt, Is.EqualTo(attempt.SubmitTime));
                Assert.That(receipt.Status, Is.EqualTo(attempt.Status));
            }
        }

        [Test]
        public void AnswerVersionIsIndependentOfSqlDateTimePrecision()
        {
            var second = new DateTime(2026, 11, 25, 4, 0, 0);
            var created = new ExamAttemptAnswer { AnswerRevision = 0, UpdatedAt = second.AddTicks(40001) };
            var persisted = new ExamAttemptAnswer { AnswerRevision = 0, UpdatedAt = second.AddMilliseconds(3) };
            var edited = new ExamAttemptAnswer { AnswerRevision = 1, UpdatedAt = persisted.UpdatedAt };

            Assert.That(ExamWorkflowService.AnswerVersion(created), Is.EqualTo("0"));
            Assert.That(ExamWorkflowService.AnswerVersion(persisted), Is.EqualTo("0"));
            Assert.That(ExamWorkflowService.AnswerVersion(edited), Is.EqualTo("1"));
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

        [TestCase(-1, 700, 0, 6)]
        [TestCase(2500, 2, 2500, 2)]
        [TestCase(8000, -2, 5500, 0)]
        public void FocusEventsStayWithinAttemptWindow(int occurredMilliseconds, int duration, int expectedMilliseconds, int expectedDuration)
        {
            var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var input = new LogFocusEventsInputModel
            {
                AttemptId = 1,
                Events = new List<ExamFocusEventInputModel>
                {
                    new ExamFocusEventInputModel
                    {
                        ClientEventId = "departure",
                        EventType = ExamFocusEvent.TabHidden,
                        OccurredAtUtc = start.AddMilliseconds(occurredMilliseconds),
                        DurationSeconds = duration
                    }
                }
            };

            var entry = ExamWorkflowService.NormalizeFocusEvents(input, start, start.AddMilliseconds(5500)).Single();

            Assert.That(entry.OccurredAtUtc, Is.EqualTo(start.AddMilliseconds(expectedMilliseconds)));
            Assert.That(entry.DurationSeconds, Is.EqualTo(expectedDuration));
        }

        [Test]
        public void EmptyFocusBatchNormalizesToNoEvents()
        {
            var now = DateTime.UtcNow;
            var input = new LogFocusEventsInputModel { AttemptId = 1, EventsJson = "[]" };
            Assert.That(ExamWorkflowService.NormalizeFocusEvents(input, now, now), Is.Empty);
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
