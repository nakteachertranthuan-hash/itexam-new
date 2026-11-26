using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Controllers;
using itexam_v2.Filters;
using itexam_v2.Models.Admin;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Admin;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class SchoolYearRolloverTests
    {
        private static List<RolloverClassSnapshot> SampleClasses()
        {
            return new List<RolloverClassSnapshot>
            {
                new RolloverClassSnapshot { ClassId = 1, SchoolId = 10, ClassName = "6A1", Grade = GradeLevel.Grade6, SchoolYear = "2025-2026", IsActive = true },
                new RolloverClassSnapshot { ClassId = 2, SchoolId = 10, ClassName = "9A1", Grade = GradeLevel.Grade9, SchoolYear = "2025-2026", IsActive = true },
                new RolloverClassSnapshot { ClassId = 3, SchoolId = 10, ClassName = "7A1", Grade = GradeLevel.Grade7, SchoolYear = "2026-2027", IsActive = true },
                new RolloverClassSnapshot { ClassId = 4, SchoolId = 10, ClassName = "6A1", Grade = GradeLevel.Grade6, SchoolYear = "2026-2027", IsActive = true },
                new RolloverClassSnapshot { ClassId = 5, SchoolId = 10, ClassName = "7A2", Grade = GradeLevel.Grade7, SchoolYear = "2026-2027", IsActive = false }
            };
        }

        private static List<RolloverStudentSnapshot> SampleStudents()
        {
            return new List<RolloverStudentSnapshot>
            {
                new RolloverStudentSnapshot
                {
                    StudentId = 101, Username = "hs_an", FullName = "Nguyễn Văn An",
                    SchoolId = 10, ClassId = 1, ClassName = "6A1", Grade = GradeLevel.Grade6, SchoolYear = "2025-2026", IsActive = true
                },
                new RolloverStudentSnapshot
                {
                    StudentId = 102, Username = "hs_binh", FullName = "Trần Thị Bình",
                    SchoolId = 10, ClassId = 1, ClassName = "6A1", Grade = GradeLevel.Grade6, SchoolYear = "2025-2026", IsActive = true
                },
                new RolloverStudentSnapshot
                {
                    StudentId = 103, Username = "hs_cuong", FullName = "Lê Văn Cường",
                    SchoolId = 10, ClassId = 2, ClassName = "9A1", Grade = GradeLevel.Grade9, SchoolYear = "2025-2026", IsActive = true
                }
            };
        }

        [Test]
        public void SuggestNextSchoolYear_IncrementsStandardYearRange()
        {
            Assert.That(SchoolYearRollover.SuggestNextSchoolYear("2025-2026"), Is.EqualTo("2026-2027"));
            Assert.That(SchoolYearRollover.SuggestNextSchoolYear(" 2026 - 2027 "), Is.EqualTo("2027-2028"));
        }

        [Test]
        public void SuggestTargetClassId_MatchesNextGradeClassNameAndReturnsNullForGrade9()
        {
            var classes = SampleClasses();
            var src6A1 = classes.First(c => c.ClassId == 1);
            var src9A1 = classes.First(c => c.ClassId == 2);
            var nextYearClasses = classes.Where(c => c.SchoolYear == "2026-2027").ToList();

            Assert.That(SchoolYearRollover.SuggestTargetClassId(src6A1, nextYearClasses), Is.EqualTo(3));
            Assert.That(SchoolYearRollover.SuggestTargetClassId(src9A1, nextYearClasses), Is.Null);
        }

        [Test]
        public void TryParseAction_SupportsVietnameseAndEnglishCodes()
        {
            Assert.That(SchoolYearRollover.TryParseAction("LenLop", out var a1) && a1 == ClassRolloverAction.Promote, Is.True);
            Assert.That(SchoolYearRollover.TryParseAction("Ở lại lớp", out var a2) && a2 == ClassRolloverAction.Retain, Is.True);
            Assert.That(SchoolYearRollover.TryParseAction("TotNghiep", out var a3) && a3 == ClassRolloverAction.Graduate, Is.True);
            Assert.That(SchoolYearRollover.TryParseAction("Chuyển lớp", out var a4) && a4 == ClassRolloverAction.Transfer, Is.True);
            Assert.That(SchoolYearRollover.TryParseAction("Giữ nguyên", out var a5) && a5 == ClassRolloverAction.Keep, Is.True);
            Assert.That(SchoolYearRollover.TryParseAction("invalid_action", out _), Is.False);
        }

        [Test]
        public void BuildPreview_ValidPromoteRetainGraduateAndKeep()
        {
            var items = new List<RolloverItemInputModel>
            {
                new RolloverItemInputModel { RowNumber = 1, StudentId = 101, Action = ClassRolloverAction.Promote, TargetClassId = 3 },
                new RolloverItemInputModel { RowNumber = 2, StudentId = 102, Action = ClassRolloverAction.Retain, TargetClassId = 4 },
                new RolloverItemInputModel { RowNumber = 3, StudentId = 103, Action = ClassRolloverAction.Graduate }
            };

            var preview = SchoolYearRollover.BuildPreview(
                "THCS Chu Văn An", 10, null, "2026-2027", items, SampleStudents(), SampleClasses());

            Assert.That(preview.ErrorRows, Is.EqualTo(0));
            Assert.That(preview.ValidRows, Is.EqualTo(3));
            Assert.That(preview.PromoteCount, Is.EqualTo(1));
            Assert.That(preview.RetainCount, Is.EqualTo(1));
            Assert.That(preview.GraduateCount, Is.EqualTo(1));
            Assert.That(preview.Rows[2].WillLockAccount, Is.True);
            Assert.That(preview.Rows[2].TargetClassId, Is.Null);
        }

        [Test]
        public void BuildPreview_RejectsInvalidGradeOrInactiveTargetOrDuplicateStudent()
        {
            var items = new List<RolloverItemInputModel>
            {
                // Promote to same grade -> error
                new RolloverItemInputModel { RowNumber = 1, StudentId = 101, Action = ClassRolloverAction.Promote, TargetClassId = 4 },
                // Duplicate student -> error
                new RolloverItemInputModel { RowNumber = 2, StudentId = 101, Action = ClassRolloverAction.Promote, TargetClassId = 3 },
                // Inactive target class -> error
                new RolloverItemInputModel { RowNumber = 3, StudentId = 102, Action = ClassRolloverAction.Promote, TargetClassId = 5 },
                // Graduate with target class -> error
                new RolloverItemInputModel { RowNumber = 4, StudentId = 103, Action = ClassRolloverAction.Graduate, TargetClassId = 3 }
            };

            var preview = SchoolYearRollover.BuildPreview(
                "THCS Chu Văn An", 10, null, "2026-2027", items, SampleStudents(), SampleClasses());

            Assert.That(preview.ErrorRows, Is.EqualTo(4));
            Assert.That(preview.ValidRows, Is.EqualTo(0));
        }

        [Test]
        public void BuildPreview_DisambiguatesSameClassNameByTargetSchoolYear()
        {
            // "6A1" exists in both 2025-2026 and 2026-2027
            var ambiguous = SchoolYearRollover.BuildPreview(
                "THCS Chu Văn An", 10, null, null,
                new List<RolloverItemInputModel>
                {
                    new RolloverItemInputModel { RowNumber = 1, Username = "hs_an", Action = ClassRolloverAction.Retain, TargetClassName = "6A1" }
                },
                SampleStudents(), SampleClasses());
            Assert.That(ambiguous.ErrorRows, Is.EqualTo(1));

            var resolved = SchoolYearRollover.BuildPreview(
                "THCS Chu Văn An", 10, null, "2026-2027",
                new List<RolloverItemInputModel>
                {
                    new RolloverItemInputModel { RowNumber = 1, Username = "hs_an", Action = ClassRolloverAction.Retain, TargetClassName = "6A1", TargetSchoolYear = "2026-2027" }
                },
                SampleStudents(), SampleClasses());
            Assert.That(resolved.ErrorRows, Is.EqualTo(0));
            Assert.That(resolved.Rows[0].TargetClassId, Is.EqualTo(4));
        }

        [Test]
        public void TemplateWorkbook_RoundTripsThroughParseExcelStream()
        {
            var students = new List<RolloverSourceStudentItem>
            {
                new RolloverSourceStudentItem
                {
                    StudentId = 101, Username = "hs_an", FullName = "Nguyễn Văn An",
                    SourceClassId = 1, SourceClassName = "6A1", SourceGrade = GradeLevel.Grade6,
                    SuggestedAction = ClassRolloverAction.Promote, SuggestedTargetClassId = 3
                },
                new RolloverSourceStudentItem
                {
                    StudentId = 103, Username = "hs_cuong", FullName = "Lê Văn Cường",
                    SourceClassId = 2, SourceClassName = "9A1", SourceGrade = GradeLevel.Grade9,
                    SuggestedAction = ClassRolloverAction.Graduate, SuggestedTargetClassId = null
                }
            };
            var targets = new List<RolloverClassOption>
            {
                new RolloverClassOption { Id = 3, ClassName = "7A1", Grade = GradeLevel.Grade7, SchoolYear = "2026-2027", IsActive = true }
            };

            byte[] xlsx = SchoolYearRollover.BuildTemplateWorkbook("THCS CVA", "2026-2027", students, targets);
            Assert.That(xlsx.Length, Is.GreaterThan(0));

            using (var ms = new MemoryStream(xlsx))
            {
                var parsed = SchoolYearRollover.ParseExcelStream(ms, "2026-2027", out string err);
                Assert.That(err, Is.Null);
                Assert.That(parsed.Count, Is.EqualTo(2));
                Assert.That(parsed[0].Username, Is.EqualTo("hs_an"));
                Assert.That(parsed[0].Action, Is.EqualTo(ClassRolloverAction.Promote));
                Assert.That(parsed[0].TargetClassName, Is.EqualTo("7A1"));
                Assert.That(parsed[1].Username, Is.EqualTo("hs_cuong"));
                Assert.That(parsed[1].Action, Is.EqualTo(ClassRolloverAction.Graduate));
                Assert.That(parsed[1].TargetClassName, Is.Empty);
            }
        }

        [Test]
        public void AdminManageController_RolloverPostActionsRequireAntiForgeryAndAdminAuth()
        {
            var controllerType = typeof(AdminManageController);
            Assert.That(controllerType.GetCustomAttribute<CustomAuthAttribute>(), Is.Not.Null);

            string[] postActions =
            {
                nameof(AdminManageController.PreviewClassRollover),
                nameof(AdminManageController.ExecuteClassRollover),
                nameof(AdminManageController.PreviewClassRolloverExcel),
                nameof(AdminManageController.ExecuteClassRolloverExcel)
            };

            foreach (var name in postActions)
            {
                var method = controllerType.GetMethod(name);
                Assert.That(method, Is.Not.Null, $"Missing method {name}");
                Assert.That(method.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null, $"{name} must have [HttpPost]");
                Assert.That(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null, $"{name} must have [ValidateAntiForgeryToken]");
            }
        }

        [Test]
        public void Entities_ExposeClassHistoryAndClassSnapshots()
        {
            Assert.That(typeof(ExamAttempt).GetProperty(nameof(ExamAttempt.ClassId)), Is.Not.Null);
            Assert.That(typeof(StudentPractice).GetProperty(nameof(StudentPractice.ClassId)), Is.Not.Null);
            Assert.That(typeof(StudentClassHistory).GetProperty(nameof(StudentClassHistory.RolloverBatchId)), Is.Not.Null);
        }
    }
}
