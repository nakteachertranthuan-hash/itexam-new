using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class TeacherPreviewAndFlagTests
    {
        private class StubAuthVerificationService : IAuthVerificationService
        {
            private readonly model_Result<UserSessionModel> _result;
            public int CallCount { get; private set; }
            public bool ForceDbCheck { get; private set; }
            public bool RequireCompletedProfile { get; private set; }

            public StubAuthVerificationService(model_Result<UserSessionModel> result)
            {
                _result = result;
            }

            public Task<model_Result<UserSessionModel>> VerifyActiveSessionAsync(
                bool forceDbCheck = false,
                bool requireCompletedProfile = true)
            {
                CallCount++;
                ForceDbCheck = forceDbCheck;
                RequireCompletedProfile = requireCompletedProfile;
                return Task.FromResult(_result);
            }
        }

        private static Exam CreateSampleExam(bool isPublished)
        {
            return new Exam
            {
                Id = 42,
                Title = "Đề kiểm tra giữa kỳ Tin học 10",
                DurationMinutes = 30,
                IsPublished = isPublished,
                ShuffleQuestions = false,
                ShuffleOptions = false
            };
        }

        private static List<ExamQuestion> CreateSampleExamQuestions()
        {
            var q1 = new Question
            {
                Id = 101,
                QuestionType = QuestionType.SingleChoice,
                ContentHtml = "<p>1 + 1 = ?</p>",
                OptionsJson = "{\"options\":[{\"id\":\"A\",\"text\":\"1\"},{\"id\":\"B\",\"text\":\"2\"}]}",
                AnswerKeyJson = "{\"selectedId\":\"B\"}",
                ExplanationHtml = "<p>1 cộng 1 bằng 2.</p>",
                ScoringRule = QuestionScoringRule.AllOrNothing,
                IsActive = true
            };

            var q2 = new Question
            {
                Id = 102,
                QuestionType = QuestionType.MultipleChoice,
                ContentHtml = "<p>Chọn số chẵn</p>",
                OptionsJson = "{\"options\":[{\"id\":\"A\",\"text\":\"2\"},{\"id\":\"B\",\"text\":\"3\"},{\"id\":\"C\",\"text\":\"4\"}]}",
                AnswerKeyJson = "{\"selectedIds\":[\"A\",\"C\"]}",
                ExplanationHtml = "<p>2 và 4 là số chẵn.</p>",
                ScoringRule = QuestionScoringRule.AllOrNothing,
                IsActive = true
            };

            var q3 = new Question
            {
                Id = 103,
                QuestionType = QuestionType.CloudPractice,
                ContentHtml = "<p>Thực hành vẽ sơ đồ</p>",
                OptionsJson = "{\"appType\":4,\"prompt\":\"Vẽ lưu đồ\"}",
                AnswerKeyJson = "{}",
                ExplanationHtml = null,
                ScoringRule = QuestionScoringRule.AllOrNothing,
                IsActive = true
            };

            return new List<ExamQuestion>
            {
                new ExamQuestion { ExamId = 42, QuestionId = 101, OrderIndex = 1, Score = 2.0m, Question = q1 },
                new ExamQuestion { ExamId = 42, QuestionId = 102, OrderIndex = 2, Score = 3.0m, Question = q2 },
                new ExamQuestion { ExamId = 42, QuestionId = 103, OrderIndex = 3, Score = 5.0m, Question = q3 }
            };
        }

        [Test]
        public void BuildPreviewExamPaperViewModel_DraftExam_SetsPreviewFlagsAndZeroAttempt()
        {
            var exam = CreateSampleExam(isPublished: false);
            var questions = CreateSampleExamQuestions();
            var factory = new QuestionStrategyFactory();

            var paper = ExamWorkflowService.BuildPreviewExamPaperViewModel(exam, questions, factory);

            Assert.That(paper.IsPreviewMode, Is.True);
            Assert.That(paper.PreviewIsPublished, Is.False);
            Assert.That(paper.AttemptId, Is.EqualTo(0));
            Assert.That(paper.AttemptNumber, Is.EqualTo(0));
            Assert.That(paper.StudentId, Is.EqualTo(0));
            Assert.That(paper.ExamId, Is.EqualTo(42));
            Assert.That(paper.RemainingSeconds, Is.EqualTo(30 * 60));
            Assert.That(paper.Questions.Count, Is.EqualTo(3));
            Assert.That(paper.Questions.All(q => !q.IsFlagged), Is.True);
            Assert.That(paper.Questions[0].ClientOptionsJson, Does.Not.Contain("correctId"));
        }

        [Test]
        public void GradePreviewQuestions_GradesInMemoryAndHandlesManualPracticeAndDuplicates()
        {
            var questions = CreateSampleExamQuestions();
            var factory = new QuestionStrategyFactory();

            var submitted = new List<TeacherPreviewAnswerItem>
            {
                new TeacherPreviewAnswerItem { QuestionId = 101, StudentAnswerJson = "{\"selectedId\":\"B\"}" },
                new TeacherPreviewAnswerItem { QuestionId = 101, StudentAnswerJson = "{\"selectedId\":\"A\"}" }, // duplicate ignored
                new TeacherPreviewAnswerItem { QuestionId = 102, StudentAnswerJson = "{\"selectedIds\":[\"A\"]}" }, // wrong
                new TeacherPreviewAnswerItem { QuestionId = 103, StudentAnswerJson = null }, // cloud practice -> manual
                new TeacherPreviewAnswerItem { QuestionId = 999, StudentAnswerJson = "{\"selectedId\":\"A\"}" } // unknown ignored
            };

            var result = ExamWorkflowService.GradePreviewQuestions(42, questions, submitted, factory);

            Assert.That(result.ExamId, Is.EqualTo(42));
            Assert.That(result.TotalQuestions, Is.EqualTo(3));
            Assert.That(result.CorrectCount, Is.EqualTo(1));
            Assert.That(result.ManualGradingCount, Is.EqualTo(1));
            Assert.That(result.TotalScore, Is.EqualTo(2.0m));
            Assert.That(result.MaxPossibleScore, Is.EqualTo(10.0m));

            var d1 = result.Details.Single(d => d.QuestionId == 101);
            Assert.That(d1.IsCorrect, Is.True);
            Assert.That(d1.EarnedScore, Is.EqualTo(2.0m));
            Assert.That(d1.ExplanationHtml, Does.Contain("1 cộng 1 bằng 2"));

            var d2 = result.Details.Single(d => d.QuestionId == 102);
            Assert.That(d2.IsCorrect, Is.False);
            Assert.That(d2.EarnedScore, Is.EqualTo(0m));

            var d3 = result.Details.Single(d => d.QuestionId == 103);
            Assert.That(d3.RequiresManualGrading, Is.True);
        }

        private static ItExamDbContext CreateDummyDbContext()
        {
            return (ItExamDbContext)FormatterServices.GetUninitializedObject(typeof(ItExamDbContext));
        }

        [Test]
        public async Task BuildExamPreviewForTeacherAsync_RejectsNonTeacherAndInvalidExamId()
        {
            var service = new ExamWorkflowService(
                CreateDummyDbContext(),
                new StubAuthVerificationService(model_Result<UserSessionModel>.Fail("unauth")),
                new QuestionStrategyFactory());

            var invalidIdRes = await service.BuildExamPreviewForTeacherAsync(0, new UserSessionModel { Role = UserRole.Teacher });
            Assert.That(invalidIdRes.IsSuccess, Is.False);

            var studentRes = await service.BuildExamPreviewForTeacherAsync(1, new UserSessionModel { Role = UserRole.Student });
            Assert.That(studentRes.IsSuccess, Is.False);

            var adminRes = await service.BuildExamPreviewForTeacherAsync(1, new UserSessionModel { Role = UserRole.Admin });
            Assert.That(adminRes.IsSuccess, Is.False);

            var nullUserRes = await service.BuildExamPreviewForTeacherAsync(1, null);
            Assert.That(nullUserRes.IsSuccess, Is.False);
        }

        [Test]
        public async Task GradeExamPreviewAsync_RejectsNonTeacherAndInvalidInput()
        {
            var service = new ExamWorkflowService(
                CreateDummyDbContext(),
                new StubAuthVerificationService(model_Result<UserSessionModel>.Fail("unauth")),
                new QuestionStrategyFactory());

            var nullInput = await service.GradeExamPreviewAsync(null, new UserSessionModel { Role = UserRole.Teacher });
            Assert.That(nullInput.IsSuccess, Is.False);

            var studentRes = await service.GradeExamPreviewAsync(
                new TeacherPreviewGradeInputModel { ExamId = 1 },
                new UserSessionModel { Role = UserRole.Student });
            Assert.That(studentRes.IsSuccess, Is.False);
        }

        [TestCase("0", "10", true)]
        [TestCase("5", "0", true)]
        [TestCase(null, "10", false)]
        [TestCase("5", null, false)]
        public void SaveAnswerInput_BindsZeroButRejectsMissingIds(string attemptId, string questionId, bool expectedValid)
        {
            var values = new NameValueCollection();
            if (attemptId != null) values.Add("AttemptId", attemptId);
            if (questionId != null) values.Add("QuestionId", questionId);
            var bindingContext = new ModelBindingContext
            {
                ModelMetadata = ModelMetadataProviders.Current.GetMetadataForType(null, typeof(SaveAnswerInputModel)),
                ValueProvider = new NameValueCollectionValueProvider(values, CultureInfo.InvariantCulture)
            };

            var input = (SaveAnswerInputModel)new DefaultModelBinder().BindModel(new ControllerContext(), bindingContext);

            Assert.That(bindingContext.ModelState.IsValid, Is.EqualTo(expectedValid));
            Assert.That(input.AttemptId, Is.EqualTo(attemptId == null ? (int?)null : int.Parse(attemptId)));
            Assert.That(input.QuestionId, Is.EqualTo(questionId == null ? (int?)null : int.Parse(questionId)));
        }

        [TestCase("0", "10", true)]
        [TestCase("5", "0", true)]
        [TestCase(null, "10", false)]
        [TestCase("5", null, false)]
        public void PracticeGradeInput_BindsZeroButRejectsMissingIds(string attemptId, string questionId, bool expectedValid)
        {
            var values = new NameValueCollection();
            if (attemptId != null) values.Add("AttemptId", attemptId);
            if (questionId != null) values.Add("QuestionId", questionId);
            var bindingContext = new ModelBindingContext
            {
                ModelMetadata = ModelMetadataProviders.Current.GetMetadataForType(null, typeof(PracticeGradeInputModel)),
                ValueProvider = new NameValueCollectionValueProvider(values, CultureInfo.InvariantCulture)
            };
            var input = (PracticeGradeInputModel)new DefaultModelBinder().BindModel(new ControllerContext(), bindingContext);

            Assert.That(bindingContext.ModelState.IsValid, Is.EqualTo(expectedValid));
            Assert.That(input.AttemptId, Is.EqualTo(attemptId == null ? (int?)null : int.Parse(attemptId)));
            Assert.That(input.QuestionId, Is.EqualTo(questionId == null ? (int?)null : int.Parse(questionId)));
        }

        [Test]
        public void AnswerVersionIsIndependentOfUpdatedAt()
        {
            var answer = new ExamAttemptAnswer { AnswerRevision = 5, UpdatedAt = DateTime.Now };
            Assert.That(ExamWorkflowService.AnswerVersion(answer), Is.EqualTo("5"));
            answer.UpdatedAt = answer.UpdatedAt.AddSeconds(30);
            Assert.That(ExamWorkflowService.AnswerVersion(answer), Is.EqualTo("5"));
        }

        [Test]
        public void FinalAnswerAppliesOnlyMatchingVersionAndRetriesAreIdempotent()
        {
            var now = new DateTime(2026, 12, 25, 1, 2, 3);
            var answer = new ExamAttemptAnswer { AnswerRevision = 2, StudentAnswerJson = "old", UpdatedAt = now.AddMinutes(-1) };
            var input = new SaveAnswerInputModel { ExpectedAnswerRevision = 2, StudentAnswerJson = "new" };
            Assert.That(ExamWorkflowService.TryApplyFinalAnswer(answer, input, now), Is.True);
            Assert.That(answer.AnswerRevision, Is.EqualTo(3));
            Assert.That(answer.UpdatedAt, Is.EqualTo(now));
            Assert.That(ExamWorkflowService.TryApplyFinalAnswer(answer, input, now.AddSeconds(1)), Is.True);
            Assert.That(answer.AnswerRevision, Is.EqualTo(3));
            Assert.That(answer.UpdatedAt, Is.EqualTo(now));

            input.StudentAnswerJson = "NEW";
            Assert.That(ExamWorkflowService.TryApplyFinalAnswer(answer, input, now), Is.False);
            Assert.That(answer.StudentAnswerJson, Is.EqualTo("new"));
            input.ExpectedAnswerRevision = null;
            Assert.That(ExamWorkflowService.TryApplyFinalAnswer(answer, input, now), Is.False);
            input.ExpectedAnswerRevision = 4;
            Assert.That(ExamWorkflowService.TryApplyFinalAnswer(answer, input, now), Is.False);
            Assert.That(answer.AnswerRevision, Is.EqualTo(3));
        }

        [TestCase(0, 10, SessionVerifyStatus.SessionExpired)]
        [TestCase(5, 0, SessionVerifyStatus.SessionExpired)]
        [TestCase(null, 10, SessionVerifyStatus.Valid)]
        [TestCase(5, null, SessionVerifyStatus.Valid)]
        public async Task SaveSingleAnswerAsync_VerifiesSessionOnlyWhenBothIdsArePresent(
            int? attemptId, int? questionId, SessionVerifyStatus expectedStatus)
        {
            var service = new ExamWorkflowService(
                CreateDummyDbContext(),
                new StubAuthVerificationService(model_Result<UserSessionModel>.SessionFail(SessionVerifyStatus.SessionExpired, "Phiên hết hạn")),
                new QuestionStrategyFactory());

            var result = await service.SaveSingleAnswerAsync(new SaveAnswerInputModel
            {
                AttemptId = attemptId,
                QuestionId = questionId
            });

            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.VerifyStatus, Is.EqualTo(expectedStatus));
        }

        [TestCase(0, SessionVerifyStatus.SessionExpired)]
        [TestCase(null, SessionVerifyStatus.Valid)]
        public async Task SubmitAndGradeExamAsync_VerifiesSessionWhenAttemptIdIsZero(int? attemptId, SessionVerifyStatus expectedStatus)
        {
            var service = new ExamWorkflowService(
                CreateDummyDbContext(),
                new StubAuthVerificationService(model_Result<UserSessionModel>.SessionFail(SessionVerifyStatus.SessionExpired, "Phiên hết hạn")),
                new QuestionStrategyFactory());

            var result = await service.SubmitAndGradeExamAsync(new SubmitExamInputModel { AttemptId = attemptId });

            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.VerifyStatus, Is.EqualTo(expectedStatus));
        }

        [Test]
        public async Task ToggleFlagQuestionAsync_RejectsInvalidInputAndUnauthenticatedSession()
        {
            var service = new ExamWorkflowService(
                CreateDummyDbContext(),
                new StubAuthVerificationService(model_Result<UserSessionModel>.SessionFail(SessionVerifyStatus.SessionExpired, "Phiên hết hạn")),
                new QuestionStrategyFactory());

            var nullRes = await service.ToggleFlagQuestionAsync(null);
            Assert.That(nullRes.IsSuccess, Is.False);

            var badAttempt = await service.ToggleFlagQuestionAsync(new ToggleFlagQuestionInputModel
            {
                AttemptId = null,
                QuestionId = 10,
                IsFlagged = true
            });
            Assert.That(badAttempt.IsSuccess, Is.False);
            Assert.That(badAttempt.VerifyStatus, Is.EqualTo(SessionVerifyStatus.Valid));

            var unauthRes = await service.ToggleFlagQuestionAsync(new ToggleFlagQuestionInputModel
            {
                AttemptId = 5,
                QuestionId = 10,
                IsFlagged = true
            });
            Assert.That(unauthRes.IsSuccess, Is.False);
            Assert.That(unauthRes.VerifyStatus, Is.EqualTo(SessionVerifyStatus.SessionExpired));
        }

        [TestCase(0, 10)]
        [TestCase(5, 0)]
        public async Task ToggleFlagQuestionAsync_VerifiesSessionWhenAnIdIsZero(int attemptId, int questionId)
        {
            var service = new ExamWorkflowService(
                CreateDummyDbContext(),
                new StubAuthVerificationService(model_Result<UserSessionModel>.SessionFail(SessionVerifyStatus.SessionExpired, "Phiên hết hạn")),
                new QuestionStrategyFactory());

            var result = await service.ToggleFlagQuestionAsync(new ToggleFlagQuestionInputModel
            {
                AttemptId = attemptId,
                QuestionId = questionId,
                IsFlagged = true
            });

            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.VerifyStatus, Is.EqualTo(SessionVerifyStatus.SessionExpired));
        }

        [Test]
        public async Task WriteSession_ReusesRequestPrincipalWithoutReverifying()
        {
            var auth = new StubAuthVerificationService(model_Result<UserSessionModel>.SessionFail(SessionVerifyStatus.SessionExpired, "expired"));
            var service = new ExamWorkflowService(CreateDummyDbContext(), auth, new QuestionStrategyFactory());
            var verified = new UserSessionModel { UserId = 123, Role = UserRole.Student, IsProfileCompleted = true };

            var result = await service.ResolveWriteSessionAsync(verified, forceDbCheck: true);

            Assert.That(result.Data, Is.SameAs(verified));
            Assert.That(auth.CallCount, Is.Zero);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task WriteSession_WithoutRequestPrincipalVerifiesCompletedProfile(bool forceDbCheck)
        {
            var auth = new StubAuthVerificationService(model_Result<UserSessionModel>.SessionFail(SessionVerifyStatus.SessionExpired, "expired"));
            var service = new ExamWorkflowService(CreateDummyDbContext(), auth, new QuestionStrategyFactory());

            var result = await service.ResolveWriteSessionAsync(null, forceDbCheck);

            Assert.That(result.VerifyStatus, Is.EqualTo(SessionVerifyStatus.SessionExpired));
            Assert.That(auth.CallCount, Is.EqualTo(1));
            Assert.That(auth.ForceDbCheck, Is.EqualTo(forceDbCheck));
            Assert.That(auth.RequireCompletedProfile, Is.True);
        }

        [Test]
        public void SubmissionReceipt_PreservesAttemptZeroAndSnapshotScoreSemantics()
        {
            var attempt = new ExamAttempt { Id = 0, TotalScore = 2.50m };

            var receipt = ExamWorkflowService.BuildSubmissionReceipt(attempt, new decimal?[] { 1.25m, 2.50m }, true);

            Assert.That(receipt.AttemptId, Is.Zero);
            Assert.That(receipt.TotalScore, Is.EqualTo(2.50m));
            Assert.That(receipt.MaxPossibleScore, Is.EqualTo(3.75m));
            Assert.That(ExamWorkflowService.BuildSubmissionReceipt(attempt, new decimal?[] { 1m, null }, true).MaxPossibleScore, Is.Null);
            Assert.That(ExamWorkflowService.BuildSubmissionReceipt(attempt, new decimal?[0], true).MaxPossibleScore, Is.Null);
        }

        [Test]
        public void SubmissionReceipt_HidesBothScoresWhenResultsAreNotPublished()
        {
            var attempt = new ExamAttempt { Id = 10, TotalScore = 7.5m };
            var receipt = ExamWorkflowService.BuildSubmissionReceipt(attempt, new decimal?[] { 10m }, false);

            Assert.That(receipt.AttemptId, Is.EqualTo(10));
            Assert.That(receipt.TotalScore, Is.Null);
            Assert.That(receipt.MaxPossibleScore, Is.Null);
            Assert.That(attempt.TotalScore, Is.EqualTo(7.5m));
        }

        [Test]
        public void ExamAttemptAnswer_IsFlagged_DefaultsToFalse()
        {
            var answer = new ExamAttemptAnswer();
            Assert.That(answer.IsFlagged, Is.False);
        }

        [Test]
        public void CanTeacherPreviewExam_EnforcesSameSchoolAndAssignedSubject()
        {
            var scope = new AccessScopeService(CreateDummyDbContext());
            var teacher = new UserSessionModel
            {
                UserId = 10,
                Role = UserRole.Teacher,
                SchoolId = 1,
                SubjectId = 5
            };

            Assert.That(ExamWorkflowService.CanTeacherPreviewExam(teacher, 1, 5, scope), Is.True);
            Assert.That(ExamWorkflowService.CanTeacherPreviewExam(teacher, 1, 6, scope), Is.False);
            Assert.That(ExamWorkflowService.CanTeacherPreviewExam(teacher, 2, 5, scope), Is.False);
            Assert.That(ExamWorkflowService.CanTeacherPreviewExam(
                new UserSessionModel { UserId = 11, Role = UserRole.Student, SchoolId = 1, SubjectId = 5 },
                1, 5, scope), Is.False);
        }
    }
}
