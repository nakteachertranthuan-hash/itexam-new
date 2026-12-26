using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class WrongQuestionPracticeTests
    {
        private static Question BuildSingleChoiceQuestion(int id, bool isActive = true)
        {
            return new Question
            {
                Id = id,
                QuestionType = QuestionType.SingleChoice,
                ContentHtml = "<p>Câu hỏi " + id + "</p>",
                OptionsJson = "{\"options\":[{\"id\":\"A\",\"text\":\"Đáp án A\"},{\"id\":\"B\",\"text\":\"Đáp án B\"}]}",
                AnswerKeyJson = "{\"correctId\":\"A\"}",
                ExplanationHtml = "<p>Giải thích " + id + "</p>",
                IsActive = isActive
            };
        }

        private static Question BuildCloudPracticeQuestion(int id)
        {
            return new Question
            {
                Id = id,
                QuestionType = QuestionType.CloudPractice,
                ContentHtml = "<p>Thực hành " + id + "</p>",
                OptionsJson = "{}",
                AnswerKeyJson = "{}",
                IsActive = true
            };
        }

        private static WrongQuestionPracticeService CreateServiceWithUninitializedDb()
        {
            var fakeDb = (ItExamDbContext)FormatterServices.GetUninitializedObject(typeof(ItExamDbContext));
            return new WrongQuestionPracticeService(fakeDb, new QuestionStrategyFactory());
        }

        [Test]
        public void PublishedWrongAnswers_OnlyAllowsDisclosedOwnedSubmittedResults()
        {
            var hidden = new ExamAttemptAnswer
            {
                QuestionId = 1, Question = BuildSingleChoiceQuestion(1),
                Attempt = new ExamAttempt
                {
                    StudentId = 7, Status = ExamAttemptStatus.Submitted,
                    Exam = new Exam { SchoolId = 2, AllowStudentViewResult = false }
                }
            };
            var published = new ExamAttemptAnswer
            {
                QuestionId = 2, Question = BuildSingleChoiceQuestion(2),
                Attempt = new ExamAttempt
                {
                    StudentId = 7, Status = ExamAttemptStatus.TimeoutSubmitted,
                    Exam = new Exam { SchoolId = 2, AllowStudentViewResult = true }
                }
            };
            var foreign = new ExamAttemptAnswer
            {
                QuestionId = 3, Question = BuildSingleChoiceQuestion(3),
                Attempt = new ExamAttempt
                {
                    StudentId = 8, Status = ExamAttemptStatus.Submitted,
                    Exam = new Exam { SchoolId = 2, AllowStudentViewResult = true }
                }
            };
            var legacy = new ExamAttemptAnswer
            {
                QuestionId = 4, Question = BuildSingleChoiceQuestion(4),
                Attempt = published.Attempt
            };
            foreach (var item in new[] { hidden, published, foreign })
            {
                item.QuestionTypeAtStart = QuestionType.SingleChoice;
                item.ScoringRuleAtStart = QuestionScoringRule.AllOrNothing;
            }
            var answers = new[] { hidden, published, foreign, legacy }.AsQueryable();
            Assert.That(WrongQuestionPracticeService.PublishedWrongAnswers(answers, 7, 2)
                .Select(a => a.QuestionId), Is.EqualTo(new[] { 2 }));

            hidden.Attempt.Exam.AllowStudentViewResult = true;
            Assert.That(WrongQuestionPracticeService.PublishedWrongAnswers(answers, 7, 2)
                .Select(a => a.QuestionId), Is.EqualTo(new[] { 1, 2 }));
        }

        [Test]
        public void BuildWrongQuestionPage_AggregatesDuplicates_ExcludesCloudAndInactive()
        {
            var q1 = BuildSingleChoiceQuestion(101);
            var qInactive = BuildSingleChoiceQuestion(102, isActive: false);
            var qCloud = BuildCloudPracticeQuestion(103);

            var rows = new List<WrongQuestionPracticeService.WrongAnswerProjection>
            {
                new WrongQuestionPracticeService.WrongAnswerProjection
                {
                    QuestionId = 101, ExamId = 10, ExamTitle = "Đề 1",
                    SubmittedAt = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc),
                    Question = q1
                },
                new WrongQuestionPracticeService.WrongAnswerProjection
                {
                    QuestionId = 101, ExamId = 11, ExamTitle = "Đề 2",
                    SubmittedAt = new DateTime(2026, 11, 22, 8, 0, 0, DateTimeKind.Utc),
                    Question = q1
                },
                new WrongQuestionPracticeService.WrongAnswerProjection
                {
                    QuestionId = 102, ExamId = 10, ExamTitle = "Đề 1",
                    SubmittedAt = new DateTime(2026, 11, 21, 8, 0, 0, DateTimeKind.Utc),
                    Question = qInactive
                },
                new WrongQuestionPracticeService.WrongAnswerProjection
                {
                    QuestionId = 103, ExamId = 10, ExamTitle = "Đề 1",
                    SubmittedAt = new DateTime(2026, 11, 21, 8, 0, 0, DateTimeKind.Utc),
                    Question = qCloud
                }
            };

            var page = WrongQuestionPracticeService.BuildWrongQuestionPage(
                rows,
                new List<StudentWrongQuestionProgress>(),
                selectedExamId: null,
                includeMastered: false,
                strategyFactory: new QuestionStrategyFactory());

            Assert.That(page.TotalWrongQuestions, Is.EqualTo(1));
            Assert.That(page.NeedReviewCount, Is.EqualTo(1));
            Assert.That(page.MasteredCount, Is.EqualTo(0));
            Assert.That(page.Items.Count, Is.EqualTo(1));
            Assert.That(page.Items[0].QuestionId, Is.EqualTo(101));
            Assert.That(page.Items[0].WrongTimesInExams, Is.EqualTo(2));
            Assert.That(page.Items[0].LatestExamId, Is.EqualTo(11));
            Assert.That(page.Items[0].LatestExamTitle, Is.EqualTo("Đề 2"));
        }

        [Test]
        public void BuildWrongQuestionPage_FilterByOlderExam_StillReturnsQuestionWrongInBothExams()
        {
            var q1 = BuildSingleChoiceQuestion(201);
            var rows = new List<WrongQuestionPracticeService.WrongAnswerProjection>
            {
                new WrongQuestionPracticeService.WrongAnswerProjection
                {
                    QuestionId = 201, ExamId = 10, ExamTitle = "Đề cũ",
                    SubmittedAt = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc),
                    Question = q1
                },
                new WrongQuestionPracticeService.WrongAnswerProjection
                {
                    QuestionId = 201, ExamId = 20, ExamTitle = "Đề mới",
                    SubmittedAt = new DateTime(2026, 11, 25, 8, 0, 0, DateTimeKind.Utc),
                    Question = q1
                }
            };

            var page = WrongQuestionPracticeService.BuildWrongQuestionPage(
                rows,
                new List<StudentWrongQuestionProgress>(),
                selectedExamId: 10,
                includeMastered: false,
                strategyFactory: new QuestionStrategyFactory());

            Assert.That(page.ExamFilters.Count, Is.EqualTo(2));
            Assert.That(page.Items.Count, Is.EqualTo(1));
            Assert.That(page.Items[0].QuestionId, Is.EqualTo(201));
        }

        [Test]
        public void BuildWrongQuestionPage_MasteredState_ResetsIfWrongAgainLater_AndRespectsIncludeMastered()
        {
            var qMastered = BuildSingleChoiceQuestion(301);
            var qRelapsed = BuildSingleChoiceQuestion(302);

            var rows = new List<WrongQuestionPracticeService.WrongAnswerProjection>
            {
                new WrongQuestionPracticeService.WrongAnswerProjection
                {
                    AnswerId = 1001, QuestionId = 301, ExamId = 1, ExamTitle = "Đề A",
                    SubmittedAt = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc),
                    Question = qMastered
                },
                new WrongQuestionPracticeService.WrongAnswerProjection
                {
                    AnswerId = 1002, QuestionId = 302, ExamId = 1, ExamTitle = "Đề A",
                    SubmittedAt = new DateTime(2026, 11, 24, 8, 0, 0, DateTimeKind.Utc),
                    Question = qRelapsed
                }
            };

            var progress = new List<StudentWrongQuestionProgress>
            {
                new StudentWrongQuestionProgress
                {
                    QuestionId = 301,
                    LastPracticedSnapshotAnswerId = 1001,
                    LastWrongAtUtc = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc),
                    IsMastered = true,
                    PracticeAttempts = 1,
                    CorrectPracticeCount = 1,
                    LastPracticedAtUtc = new DateTime(2026, 11, 21, 8, 0, 0, DateTimeKind.Utc)
                },
                new StudentWrongQuestionProgress
                {
                    QuestionId = 302,
                    LastPracticedSnapshotAnswerId = 999,
                    LastWrongAtUtc = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc),
                    IsMastered = true,
                    PracticeAttempts = 2,
                    CorrectPracticeCount = 1,
                    LastPracticedAtUtc = new DateTime(2026, 11, 22, 8, 0, 0, DateTimeKind.Utc)
                }
            };

            var hiddenPage = WrongQuestionPracticeService.BuildWrongQuestionPage(
                rows, progress, selectedExamId: null, includeMastered: false, strategyFactory: new QuestionStrategyFactory());

            Assert.That(hiddenPage.TotalWrongQuestions, Is.EqualTo(2));
            Assert.That(hiddenPage.MasteredCount, Is.EqualTo(1));
            Assert.That(hiddenPage.NeedReviewCount, Is.EqualTo(1));
            Assert.That(hiddenPage.Items.Select(i => i.QuestionId).ToList(), Is.EqualTo(new[] { 302 }));
            Assert.That(hiddenPage.Items[0].IsMastered, Is.False);

            var fullPage = WrongQuestionPracticeService.BuildWrongQuestionPage(
                rows, progress, selectedExamId: null, includeMastered: true, strategyFactory: new QuestionStrategyFactory());

            Assert.That(fullPage.Items.Count, Is.EqualTo(2));
            Assert.That(fullPage.Items[0].QuestionId, Is.EqualTo(302));
            Assert.That(fullPage.Items[1].QuestionId, Is.EqualTo(301));
            Assert.That(fullPage.Items[1].IsMastered, Is.True);
        }

        [TestCase(null)]
        [TestCase(10)]
        [TestCase(11)]
        public void MasteryRequiresExactSnapshotIdentityEvenWhenTimestampsTie(int? previousSnapshot)
        {
            var question = BuildSingleChoiceQuestion(1);
            var sameTime = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc);
            var page = WrongQuestionPracticeService.BuildWrongQuestionPage(new[]
            {
                new WrongQuestionPracticeService.WrongAnswerProjection { QuestionId=1, AnswerId=10, ExamId=1, SubmittedAt=sameTime, Question=question },
                new WrongQuestionPracticeService.WrongAnswerProjection { QuestionId=1, AnswerId=11, ExamId=2, SubmittedAt=sameTime, Question=question }
            }, new[] { new StudentWrongQuestionProgress { QuestionId=1, IsMastered=true,
                LastWrongAtUtc=sameTime, LastPracticedAtUtc=sameTime.AddDays(1), LastPracticedSnapshotAnswerId=previousSnapshot,
                PracticeAttempts=7, CorrectPracticeCount=5 } }, null, true, new QuestionStrategyFactory());
            var item = page.Items.Single();
            Assert.That(item.SnapshotAnswerId, Is.EqualTo(11));
            Assert.That(item.IsMastered, Is.EqualTo(previousSnapshot==11));
            Assert.That(item.PracticeAttempts, Is.EqualTo(7));
            Assert.That(item.CorrectPracticeCount, Is.EqualTo(5));
        }

        [Test]
        public void ApplyPracticeOutcome_CorrectSetsMastered_IncorrectClearsMastered()
        {
            var progress = new StudentWrongQuestionProgress
            {
                StudentId = 10,
                QuestionId = 99
            };
            var lastWrong = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc);
            var t1 = new DateTime(2026, 11, 21, 9, 0, 0, DateTimeKind.Utc);
            var t2 = new DateTime(2026, 11, 22, 9, 0, 0, DateTimeKind.Utc);

            WrongQuestionPracticeService.ApplyPracticeOutcome(progress, isCorrect: true, lastWrongAtUtc: lastWrong, practicedAtUtc: t1, snapshotAnswerId: 17);
            Assert.That(progress.PracticeAttempts, Is.EqualTo(1));
            Assert.That(progress.CorrectPracticeCount, Is.EqualTo(1));
            Assert.That(progress.IsMastered, Is.True);
            Assert.That(progress.LastPracticedAtUtc, Is.EqualTo(t1));
            Assert.That(progress.LastPracticedSnapshotAnswerId, Is.EqualTo(17));

            WrongQuestionPracticeService.ApplyPracticeOutcome(progress, isCorrect: false, lastWrongAtUtc: lastWrong, practicedAtUtc: t2, snapshotAnswerId: 18);
            Assert.That(progress.PracticeAttempts, Is.EqualTo(2));
            Assert.That(progress.CorrectPracticeCount, Is.EqualTo(1));
            Assert.That(progress.IsMastered, Is.False);
            Assert.That(progress.LastPracticedAtUtc, Is.EqualTo(t2));
            Assert.That(progress.LastPracticedSnapshotAnswerId, Is.EqualTo(18));
        }

        [Test]
        public async Task GetWrongQuestionsAsync_RejectsNonStudentOrMissingSchool()
        {
            var service = CreateServiceWithUninitializedDb();

            var teacherRes = await service.GetWrongQuestionsAsync(new UserSessionModel
            {
                UserId = 1,
                Role = UserRole.Teacher,
                SchoolId = 1
            });
            Assert.That(teacherRes.IsSuccess, Is.False);

            var noSchoolRes = await service.GetWrongQuestionsAsync(new UserSessionModel
            {
                UserId = 2,
                Role = UserRole.Student,
                SchoolId = null
            });
            Assert.That(noSchoolRes.IsSuccess, Is.False);
        }

        [Test]
        public async Task CheckPracticeAnswerAsync_RejectsNonStudentOrEmptyAnswer()
        {
            var service = CreateServiceWithUninitializedDb();

            var teacherRes = await service.CheckPracticeAnswerAsync(
                new WrongQuestionPracticeCheckInputModel { QuestionId = 1, SnapshotAnswerId = 10, StudentAnswerJson = "{\"selectedId\":\"A\"}" },
                new UserSessionModel { UserId = 1, Role = UserRole.Teacher, SchoolId = 1 });
            Assert.That(teacherRes.IsSuccess, Is.False);

            var emptyRes = await service.CheckPracticeAnswerAsync(
                new WrongQuestionPracticeCheckInputModel { QuestionId = 1, SnapshotAnswerId = 10, StudentAnswerJson = "   " },
                new UserSessionModel { UserId = 2, Role = UserRole.Student, SchoolId = 1 });
            Assert.That(emptyRes.IsSuccess, Is.False);
        }

        [Test]
        public void ExamController_WrongQuestionActions_HaveExpectedSecurityAttributes()
        {
            MethodInfo getMethod = typeof(ExamController).GetMethod(nameof(ExamController.WrongQuestions));
            Assert.That(getMethod, Is.Not.Null);
            Assert.That(getMethod.GetCustomAttribute<HttpGetAttribute>(), Is.Not.Null);
            var getAuth = getMethod.GetCustomAttribute<CustomAuthAttribute>();
            Assert.That(getAuth, Is.Not.Null);
            Assert.That(getAuth.VerifyWithDatabase, Is.True);

            MethodInfo postMethod = typeof(ExamController).GetMethod(nameof(ExamController.CheckWrongQuestionPractice));
            Assert.That(postMethod, Is.Not.Null);
            Assert.That(postMethod.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null);
            Assert.That(postMethod.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);
            var postAuth = postMethod.GetCustomAttribute<CustomAuthAttribute>();
            Assert.That(postAuth, Is.Not.Null);
            Assert.That(postAuth.VerifyWithDatabase, Is.True);
        }
    }
}
