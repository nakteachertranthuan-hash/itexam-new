using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClosedXML.Excel;
using itexam_v2.Common.Enums;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Exams;
using NUnit.Framework;

namespace ItExam.Tests
{
    [TestFixture]
    public class ExamPracticeNavigationAndExcelImportTests
    {
        [Test]
        public void BuildPracticeNavigation_PrioritizesPendingAfterCurrentAndWrapsAround()
        {
            var candidates = new List<ExamWorkflowService.PracticeNavigationCandidate>
            {
                new ExamWorkflowService.PracticeNavigationCandidate
                {
                    AttemptId = 10, StudentId = 1, StudentName = "An", Username = "hs01",
                    SubmitTime = new DateTime(2026, 12, 1, 8, 0, 0), PendingPracticeCount = 1
                },
                new ExamWorkflowService.PracticeNavigationCandidate
                {
                    AttemptId = 20, StudentId = 2, StudentName = "Binh", Username = "hs02",
                    SubmitTime = new DateTime(2026, 12, 1, 8, 5, 0), PendingPracticeCount = 0
                },
                new ExamWorkflowService.PracticeNavigationCandidate
                {
                    AttemptId = 30, StudentId = 3, StudentName = "Cuong", Username = "hs03",
                    SubmitTime = new DateTime(2026, 12, 1, 8, 10, 0), PendingPracticeCount = 1
                },
                // Earlier attempt for student 3 should be ignored in favor of AttemptId = 30
                new ExamWorkflowService.PracticeNavigationCandidate
                {
                    AttemptId = 25, StudentId = 3, StudentName = "Cuong", Username = "hs03",
                    SubmitTime = new DateTime(2026, 12, 1, 7, 50, 0), PendingPracticeCount = 1
                }
            };

            // From An (pos 1): Binh is graded, so next jumps to Cuong (pending)
            var fromAn = ExamWorkflowService.BuildPracticeNavigation(10, 5, candidates);
            Assert.That(fromAn.TotalPracticeAttempts, Is.EqualTo(3));
            Assert.That(fromAn.PendingPracticeAttempts, Is.EqualTo(2));
            Assert.That(fromAn.GradedPracticeAttempts, Is.EqualTo(1));
            Assert.That(fromAn.CurrentPosition, Is.EqualTo(1));
            Assert.That(fromAn.PrevAttemptId, Is.Null);
            Assert.That(fromAn.NextAttemptId, Is.EqualTo(30));
            Assert.That(fromAn.NextStudentName, Is.EqualTo("Cuong"));
            Assert.That(fromAn.NextIsPending, Is.True);

            // From Cuong (pos 3): wraps around to An (pending)
            var fromCuong = ExamWorkflowService.BuildPracticeNavigation(30, 5, candidates);
            Assert.That(fromCuong.CurrentPosition, Is.EqualTo(3));
            Assert.That(fromCuong.PrevAttemptId, Is.EqualTo(20));
            Assert.That(fromCuong.NextAttemptId, Is.EqualTo(10));
            Assert.That(fromCuong.NextStudentName, Is.EqualTo("An"));
            Assert.That(fromCuong.NextIsPending, Is.True);
        }

        [Test]
        public void BuildPracticeNavigation_FallsBackToSequentialWhenAllGraded_AndSupportsAttemptIdZero()
        {
            var candidates = new List<ExamWorkflowService.PracticeNavigationCandidate>
            {
                new ExamWorkflowService.PracticeNavigationCandidate
                {
                    AttemptId = 0, StudentId = 1, StudentName = "An", Username = "hs01",
                    SubmitTime = new DateTime(2026, 12, 1, 8, 0, 0), PendingPracticeCount = 0
                },
                new ExamWorkflowService.PracticeNavigationCandidate
                {
                    AttemptId = 12, StudentId = 2, StudentName = "Binh", Username = "hs02",
                    SubmitTime = new DateTime(2026, 12, 1, 8, 5, 0), PendingPracticeCount = 0
                }
            };

            var fromZero = ExamWorkflowService.BuildPracticeNavigation(0, 7, candidates);
            Assert.That(fromZero.CurrentPosition, Is.EqualTo(1));
            Assert.That(fromZero.NextAttemptId, Is.EqualTo(12));
            Assert.That(fromZero.NextIsPending, Is.False);

            var fromSecond = ExamWorkflowService.BuildPracticeNavigation(12, 7, candidates);
            Assert.That(fromSecond.PrevAttemptId, Is.EqualTo(0));
            Assert.That(fromSecond.NextAttemptId, Is.Null);
        }

        [TestCase("[Thi #42]_Nguyen Van A_Cau17", true, 42, "Nguyen Van A", 17)]
        [TestCase("[Thi #42]_Nguyễn Văn A_Cau17.png", true, 42, "Nguyễn Văn A", 17)]
        [TestCase("[Thi #0]_Hoc Sinh_Cau5.docx", true, 0, "Hoc Sinh", 5)]
        [TestCase("[Thi #99]_Le_Thi_B_Cau102.xlsx", true, 99, "Le_Thi_B", 102)]
        [TestCase("Nguyen Van A", false, 0, null, 0)]
        [TestCase("[Thi #-1]_A_Cau5", false, 0, null, 0)]
        [TestCase("[Thi #12]_A_Cau0", false, 0, null, 0)]
        [TestCase("", false, 0, null, 0)]
        public void TryParseSubmissionFileName_ValidatesStandardFormatAndKnownExtensions(
            string raw, bool expectedOk, int expectedAttemptId, string expectedName, int expectedQuestionId)
        {
            var ok = ExamPracticeGradeWorkbook.TryParseSubmissionFileName(
                raw, out int attemptId, out string studentName, out int questionId);

            Assert.That(ok, Is.EqualTo(expectedOk));
            if (expectedOk)
            {
                Assert.That(attemptId, Is.EqualTo(expectedAttemptId));
                Assert.That(studentName, Is.EqualTo(expectedName));
                Assert.That(questionId, Is.EqualTo(expectedQuestionId));
            }
        }

        [Test]
        public void TemplateRoundTrip_BuildsTwoSheetsAndParsesVietnameseDecimals()
        {
            var rows = new List<PracticeGradeTemplateRow>
            {
                new PracticeGradeTemplateRow
                {
                    ExamId = 15,
                    AttemptId = 101,
                    QuestionId = 501,
                    DisplayOrder = 1,
                    FileName = ExamPracticeGradeWorkbook.BuildSubmissionFileName(101, "Nguyễn Văn An", 501),
                    StudentName = "Nguyễn Văn An",
                    ClassName = "10A1",
                    MaxScore = 5m,
                    ExistingFeedback = "Trừ 0.5đ thiếu định dạng bảng",
                    ExistingScore = 4.5m
                },
                new PracticeGradeTemplateRow
                {
                    ExamId = 15,
                    AttemptId = 102,
                    QuestionId = 501,
                    DisplayOrder = 1,
                    FileName = ExamPracticeGradeWorkbook.BuildSubmissionFileName(102, "Trần Thị Bình", 501),
                    StudentName = "Trần Thị Bình",
                    ClassName = "10A1",
                    MaxScore = 5m,
                    ExistingFeedback = string.Empty,
                    ExistingScore = null
                }
            };

            var bytes = ExamPracticeGradeWorkbook.BuildTemplate(15, "Kiểm tra HK1", "10A1", rows);
            using (var ms = new MemoryStream(bytes))
            using (var wb = new XLWorkbook(ms))
            {
                Assert.That(wb.Worksheets.Contains(ExamPracticeGradeWorkbook.DataSheet), Is.True);
                Assert.That(wb.Worksheets.Contains(ExamPracticeGradeWorkbook.GuideSheet), Is.True);

                // Simulate teacher typing Vietnamese comma decimal in row 3
                var ws = wb.Worksheet(ExamPracticeGradeWorkbook.DataSheet);
                ws.Cell(3, 3).Value = "Thiếu biểu đồ (-1đ)";
                ws.Cell(3, 4).Value = "3,75";

                using (var edited = new MemoryStream())
                {
                    wb.SaveAs(edited);
                    edited.Position = 0;

                    var parsed = ExamPracticeGradeWorkbook.ParseWorkbook(edited);
                    Assert.That(parsed.IsSuccess, Is.True, parsed.Message);
                    Assert.That(parsed.Data, Has.Count.EqualTo(2));

                    Assert.That(parsed.Data[0].ExamId, Is.EqualTo(15));
                    Assert.That(parsed.Data[0].AttemptId, Is.EqualTo(101));
                    Assert.That(parsed.Data[0].QuestionId, Is.EqualTo(501));
                    Assert.That(parsed.Data[0].Score, Is.EqualTo(4.5m));
                    Assert.That(parsed.Data[0].Feedback, Is.EqualTo("Trừ 0.5đ thiếu định dạng bảng"));

                    Assert.That(parsed.Data[1].ExamId, Is.EqualTo(15));
                    Assert.That(parsed.Data[1].AttemptId, Is.EqualTo(102));
                    Assert.That(parsed.Data[1].QuestionId, Is.EqualTo(501));
                    Assert.That(parsed.Data[1].Score, Is.EqualTo(3.75m));
                    Assert.That(parsed.Data[1].Feedback, Is.EqualTo("Thiếu biểu đồ (-1đ)"));
                }
            }
        }

        [Test]
        public void EvaluateParsedRows_ValidatesOverwriteSkipWrongExamDuplicateScoreRangeAndBlockedArtifact()
        {
            var attemptsById = new Dictionary<int, ExamPracticeGradeImportService.LoadedAttempt>
            {
                [101] = new ExamPracticeGradeImportService.LoadedAttempt
                {
                    AttemptId = 101,
                    ExamId = 15,
                    Status = ExamAttemptStatus.Submitted,
                    StudentName = "Nguyễn Văn An",
                    ClassName = "10A1",
                    Answers = new List<ExamPracticeGradeImportService.LoadedAnswer>
                    {
                        new ExamPracticeGradeImportService.LoadedAnswer
                        {
                            Id = 1, QuestionId = 501, RequiresManualGrading = true,
                            MaxScoreAtStart = 5m, EarnedScore = 0m, ManualGradedAt = null
                        }
                    }
                },
                [102] = new ExamPracticeGradeImportService.LoadedAttempt
                {
                    AttemptId = 102,
                    ExamId = 15,
                    Status = ExamAttemptStatus.Submitted,
                    StudentName = "Trần Thị Bình",
                    ClassName = "10A1",
                    Answers = new List<ExamPracticeGradeImportService.LoadedAnswer>
                    {
                        new ExamPracticeGradeImportService.LoadedAnswer
                        {
                            Id = 2, QuestionId = 501, RequiresManualGrading = true,
                            MaxScoreAtStart = 5m, EarnedScore = 4.0m,
                            ManualGradedAt = new DateTime(2026, 12, 1, 9, 0, 0)
                        }
                    }
                },
                [103] = new ExamPracticeGradeImportService.LoadedAttempt
                {
                    AttemptId = 103,
                    ExamId = 15,
                    Status = ExamAttemptStatus.Submitted,
                    StudentName = "Lê Văn Cường",
                    ClassName = "10A1",
                    Answers = new List<ExamPracticeGradeImportService.LoadedAnswer>
                    {
                        new ExamPracticeGradeImportService.LoadedAnswer
                        {
                            Id = 3, QuestionId = 501, RequiresManualGrading = true,
                            MaxScoreAtStart = 5m, EarnedScore = 0m, ManualGradedAt = null
                        }
                    }
                }
            };

            // Attempt 103 has a Drive file that was never verified -> BlocksGrading == true
            var artifactsByKey = new Dictionary<(int AttemptId, int QuestionId), ExamPracticeArtifactSummary>
            {
                [(101, 501)] = new ExamPracticeArtifactSummary
                {
                    QuestionId = 501, HasDriveFile = true, HasPrivateDriveFile = true,
                    DriveLockedAt = DateTime.UtcNow, DriveVerifiedAtUtc = DateTime.UtcNow
                },
                [(102, 501)] = new ExamPracticeArtifactSummary
                {
                    QuestionId = 501, HasDriveFile = true, HasPrivateDriveFile = true,
                    DriveLockedAt = DateTime.UtcNow, DriveVerifiedAtUtc = DateTime.UtcNow
                },
                [(103, 501)] = new ExamPracticeArtifactSummary
                {
                    QuestionId = 501, HasDriveFile = true, HasContent = false,
                    DriveVerifiedAtUtc = null, CaptureError = "Drive verification pending"
                }
            };

            var parsedRows = new List<PracticeGradeImportParsedRow>
            {
                // 1. Valid new grade
                new PracticeGradeImportParsedRow
                {
                    RowNumber = 2, ExamId = 15, AttemptId = 101, QuestionId = 501,
                    RawFileName = "[Thi #101]_Nguyễn Văn An_Cau501", StudentNameInFile = "Nguyễn Văn An",
                    Feedback = "Làm tốt", Score = 4.5m
                },
                // 2. Valid overwrite of existing grade
                new PracticeGradeImportParsedRow
                {
                    RowNumber = 3, ExamId = 15, AttemptId = 102, QuestionId = 501,
                    RawFileName = "[Thi #102]_Trần Thị Bình_Cau501.png", StudentNameInFile = "Trần Thị Bình",
                    Feedback = "Chấm lại", Score = 5m
                },
                // 3. Duplicate of (101, 501)
                new PracticeGradeImportParsedRow
                {
                    RowNumber = 4, ExamId = 15, AttemptId = 101, QuestionId = 501,
                    RawFileName = "[Thi #101]_Nguyễn Văn An_Cau501", StudentNameInFile = "Nguyễn Văn An",
                    Feedback = "Trùng", Score = 3m
                },
                // 4. Wrong ExamId
                new PracticeGradeImportParsedRow
                {
                    RowNumber = 5, ExamId = 99, AttemptId = 101, QuestionId = 501,
                    RawFileName = "[Thi #101]_Nguyễn Văn An_Cau501", StudentNameInFile = "Nguyễn Văn An",
                    Feedback = "Sai đề", Score = 4m
                },
                // 5. Blocked/unverified artifact
                new PracticeGradeImportParsedRow
                {
                    RowNumber = 6, ExamId = 15, AttemptId = 103, QuestionId = 501,
                    RawFileName = "[Thi #103]_Lê Văn Cường_Cau501", StudentNameInFile = "Lê Văn Cường",
                    Feedback = "Chưa xác minh", Score = 4m
                },
                // 6. Score exceeds MaxPoints (using a fresh attempt or same after duplicate check: use 101? no, test 102 overwrite already seen, so test score > max on a separate row or check error)
                new PracticeGradeImportParsedRow
                {
                    RowNumber = 7, ExamId = 15, AttemptId = 101, QuestionId = 501,
                    RawFileName = "[Thi #101]_Nguyễn Văn An_Cau501", StudentNameInFile = "Nguyễn Văn An",
                    Feedback = "", Score = null, IsSkipped = true
                },
                // 7. Out-of-scope attempt (not in scoped map)
                new PracticeGradeImportParsedRow
                {
                    RowNumber = 8, ExamId = 15, AttemptId = 999, QuestionId = 501,
                    RawFileName = "[Thi #999]_Khác Trường_Cau501", StudentNameInFile = "Khác Trường",
                    Feedback = "Ngoài quyền", Score = 4m
                }
            };

            var rows = ExamPracticeGradeImportService.EvaluateParsedRows(15, parsedRows, attemptsById, artifactsByKey);

            Assert.That(rows.Count(r => r.Status == "Valid" || r.Status == "Overwrite"), Is.EqualTo(2));
            Assert.That(rows.Count(r => r.Status == "Overwrite"), Is.EqualTo(1));
            Assert.That(rows.Count(r => r.Status == "Skipped"), Is.EqualTo(1));
            Assert.That(rows.Count(r => r.Status == "Error"), Is.EqualTo(4));

            Assert.That(rows[0].Status, Is.EqualTo("Valid"));
            Assert.That(rows[1].Status, Is.EqualTo("Overwrite"));
            Assert.That(rows[2].Status, Is.EqualTo("Error"));
            Assert.That(rows[3].Status, Is.EqualTo("Error"));
            Assert.That(rows[4].Status, Is.EqualTo("Error"));
            Assert.That(rows[5].Status, Is.EqualTo("Skipped"));
            Assert.That(rows[6].Status, Is.EqualTo("Error"));
        }

        [Test]
        public void EvaluateParsedRows_RejectsScoreAboveMaxPoints()
        {
            var attemptsById = new Dictionary<int, ExamPracticeGradeImportService.LoadedAttempt>
            {
                [201] = new ExamPracticeGradeImportService.LoadedAttempt
                {
                    AttemptId = 201,
                    ExamId = 15,
                    Status = ExamAttemptStatus.Submitted,
                    StudentName = "An",
                    ClassName = "10A1",
                    Answers = new List<ExamPracticeGradeImportService.LoadedAnswer>
                    {
                        new ExamPracticeGradeImportService.LoadedAnswer
                        {
                            Id = 10, QuestionId = 501, RequiresManualGrading = true,
                            MaxScoreAtStart = 4m
                        }
                    }
                }
            };

            var rows = ExamPracticeGradeImportService.EvaluateParsedRows(
                15,
                new[]
                {
                    new PracticeGradeImportParsedRow
                    {
                        RowNumber = 2, ExamId = 15, AttemptId = 201, QuestionId = 501,
                        RawFileName = "[Thi #201]_An_Cau501", StudentNameInFile = "An",
                        Score = 4.5m
                    }
                },
                attemptsById,
                new Dictionary<(int, int), ExamPracticeArtifactSummary>());

            Assert.That(rows.Single().Status, Is.EqualTo("Error"));
        }
    }
}
