using System;
using System.Reflection;
using itexam_v2.App_Start;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Entities;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;
using NUnit.Framework;

namespace ItExam.Tests
{
    [TestFixture]
    public sealed class ExamArchitectureTests
    {
        [Test]
        public void ExamRequestGraphUsesOneCallerContextAndSeparateRequestDependencies()
        {
            // Construct only; no EF query or live Drive credential/client resolution.
            var firstStorage = new GoogleDriveStorageProvider(() => throw new InvalidOperationException("Unexpected Drive call"));
            var secondStorage = new GoogleDriveStorageProvider(() => throw new InvalidOperationException("Unexpected Drive call"));
            using (var firstDb = new ItExamDbContext())
            using (var secondDb = new ItExamDbContext())
            {
                var firstSession = new SessionHelper();
                var secondSession = new SessionHelper();
                var first = new ExamRequestServices(firstDb, firstSession, firstStorage);
                var second = new ExamRequestServices(secondDb, secondSession, secondStorage);
                AssertGraph(first, firstDb, firstSession, firstStorage);
                AssertGraph(second, secondDb, secondSession, secondStorage);
                Assert.That(first.Workflow, Is.Not.SameAs(second.Workflow));
                Assert.That(first.Auth, Is.Not.SameAs(second.Auth));
                Assert.That(first.Questions, Is.Not.SameAs(second.Questions));
                Assert.That(first.Practice, Is.Not.SameAs(second.Practice));
                Assert.That(first.Storage, Is.Not.SameAs(second.Storage));
            }
        }

        private static void AssertGraph(ExamRequestServices graph, ItExamDbContext db,
            ISessionHelper session, GoogleDriveStorageProvider storage)
        {
            // Check actual constructor wiring, not merely graph metadata. This deliberately
            // characterizes the caller-owned DbContext and shared dependencies.
            Assert.That(Dependency(graph.Auth, "_db"), Is.SameAs(db));
            Assert.That(Dependency(graph.Auth, "_sessionHelper"), Is.SameAs(session));
            Assert.That(Dependency(graph.Practice, "_db"), Is.SameAs(db));
            Assert.That(Dependency(graph.Practice, "_authVerificationService"), Is.SameAs(graph.Auth));
            Assert.That(Dependency(graph.Practice, "_storage"), Is.SameAs(storage));
            Assert.That(Dependency(graph.Workflow, "_db"), Is.SameAs(db));
            Assert.That(Dependency(graph.Workflow, "_authVerificationService"), Is.SameAs(graph.Auth));
            Assert.That(Dependency(graph.Workflow, "_questionStrategyFactory"), Is.SameAs(graph.Questions));
            Assert.That(Dependency(graph.Workflow, "_practiceService"), Is.SameAs(graph.Practice));
            Assert.That(graph.Storage, Is.SameAs(storage));
        }

        private static object Dependency(object service, string name) =>
            service.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(service);

        [Test]
        public void ReceiptPolicyKeepsScoresAndReviewDataWithheldWithoutReadingMaximums()
        {
            var attempt = new ExamAttempt
            {
                Id = 17, TotalScore = 6.5m, SubmitTime = new DateTime(2026, 12, 25, 9, 0, 0),
                Status = ExamAttemptStatus.Submitted, TeacherFeedback = "Not for hidden receipt"
            };
            var submit = ExamWorkflowService.BuildSubmissionReceipt(attempt, null, false);
            Assert.That(submit.AttemptId, Is.EqualTo(17));
            Assert.That(submit.TotalScore, Is.Null);
            Assert.That(submit.MaxPossibleScore, Is.Null);
            var result = ExamWorkflowService.BuildReceiptOnly(attempt, false);
            Assert.That(result.ReceiptOnly, Is.True);
            Assert.That(result.ResultWithheld, Is.True);
            Assert.That(result.AttemptId, Is.EqualTo(17));
            Assert.That(result.TotalScore, Is.Zero);
            Assert.That(result.MaxPossibleScore, Is.Null);
            Assert.That(result.QuestionReviews, Is.Empty);
            Assert.That(result.FocusEvents, Is.Empty);
            Assert.That(result.TeacherFeedback, Is.Null);
            Assert.That(result.SubmittedAt, Is.EqualTo(attempt.SubmitTime));
            Assert.That(result.Status, Is.EqualTo(attempt.Status));
        }

        [Test]
        public void ReceiptPolicyKeepsKnownUnknownAndEmptyMaximumsDistinct()
        {
            var attempt = new ExamAttempt { Id = 18, TotalScore = 4m, Status = ExamAttemptStatus.TimeoutSubmitted };
            var disclosed = ExamWorkflowService.BuildSubmissionReceipt(attempt, new decimal?[] { 2m, 3m }, true);
            Assert.That(disclosed.TotalScore, Is.EqualTo(4m));
            Assert.That(disclosed.MaxPossibleScore, Is.EqualTo(5m));
            Assert.That(ExamWorkflowService.BuildSubmissionReceipt(attempt, new decimal?[] { 2m, null }, true).MaxPossibleScore, Is.Null);
            Assert.That(ExamWorkflowService.BuildSubmissionReceipt(attempt, new decimal?[0], true).MaxPossibleScore, Is.Null);
            Assert.That(ExamWorkflowService.BuildSubmissionReceipt(attempt, new decimal?[] { 0m }, true).MaxPossibleScore, Is.Zero);
            var result = ExamWorkflowService.BuildReceiptOnly(attempt, true);
            Assert.That(result.ReceiptOnly, Is.True);
            Assert.That(result.ResultWithheld, Is.False);
            Assert.That(result.TotalScore, Is.EqualTo(4m));
            Assert.That(result.QuestionReviews, Is.Empty);
        }
    }
}
