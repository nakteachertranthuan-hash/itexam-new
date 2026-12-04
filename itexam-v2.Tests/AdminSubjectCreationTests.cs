using System.Text;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Models.Admin;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Admin;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class AdminSubjectCreationTests
    {
        [Test]
        public void CreateSubjectRequiresPostAndAntiForgeryToken()
        {
            var action = typeof(AdminManageController).GetMethod(nameof(AdminManageController.CreateSubject));
            Assert.That(action.IsDefined(typeof(HttpPostAttribute), true), Is.True);
            Assert.That(action.IsDefined(typeof(ValidateAntiForgeryTokenAttribute), true), Is.True);
        }

        [Test]
        public void SystemAdminCanPrepareAnActiveSubject()
        {
            var result = AdminManageService.PrepareNewSubject(
                new AdminSubjectCreateInputModel { SubjectCode = " tieng \t anh ", SubjectName = " Tiếng   Anh " },
                new UserSessionModel { Role = UserRole.Admin });

            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Data.SubjectCode, Is.EqualTo("TIENG ANH"));
            Assert.That(result.Data.SubjectName, Is.EqualTo("Tiếng Anh"));
            Assert.That(result.Data.IsActive, Is.True);
        }

        [Test]
        public void SchoolAdminCannotCreateSubjects()
        {
            var result = AdminManageService.PrepareNewSubject(
                new AdminSubjectCreateInputModel { SubjectCode = "ANH", SubjectName = "Tiếng Anh" },
                new UserSessionModel { Role = UserRole.Admin, SchoolId = 12 });

            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Data, Is.Null);
            Assert.That(result.Message, Is.EqualTo("Chỉ Quản trị viên hệ thống mới có quyền tạo môn học."));
        }

        [TestCase(null, null)]
        [TestCase(UserRole.Teacher, null)]
        [TestCase(UserRole.Student, 12)]
        public void NonAdminsCannotCreateSubjects(UserRole? role, int? schoolId)
        {
            var user = role.HasValue ? new UserSessionModel { Role = role.Value, SchoolId = schoolId } : null;
            var result = AdminManageService.PrepareNewSubject(
                new AdminSubjectCreateInputModel { SubjectCode = "ANH", SubjectName = "Tiếng Anh" }, user);

            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Data, Is.Null);
        }

        [TestCase(null, "Tiếng Anh")]
        [TestCase("ANH", "   ")]
        public void CodeAndNameAreRequired(string code, string name)
        {
            Assert.That(Prepare(code, name).IsSuccess, Is.False);
        }

        [TestCase(30, 150, true)]
        [TestCase(31, 150, false)]
        [TestCase(30, 151, false)]
        public void CodeAndNameRespectDatabaseLengths(int codeLength, int nameLength, bool expected)
        {
            Assert.That(Prepare(new string('A', codeLength), new string('B', nameLength)).IsSuccess, Is.EqualTo(expected));
        }

        [TestCase(" tieng anh ", "Ngoại ngữ", true)]
        [TestCase("EN", " TIẾNG \t ANH ", true)]
        [TestCase("TOAN", "Toán học", false)]
        public void GlobalCatalogRejectsDuplicateCodesAndNamesEvenForInactiveSubjects(string code, string name, bool expected)
        {
            var subjects = new[]
            {
                new Subject { SubjectCode = "Tieng  Anh", SubjectName = "Tiếng  Anh", IsActive = false }
            };

            Assert.That(AdminManageService.HasSubjectConflict(subjects, Prepare(code, name).Data), Is.EqualTo(expected));
        }

        [Test]
        public void DecomposedVietnameseInputIsStoredAsNfcAndConflictsWithExistingName()
        {
            const string code = "TIẾNG";
            const string name = "Tiếng Anh";
            var candidate = Prepare(code.Normalize(NormalizationForm.FormD), name.Normalize(NormalizationForm.FormD)).Data;
            var subjects = new[] { new Subject { SubjectCode = "ANH", SubjectName = name } };

            Assert.That(candidate.SubjectCode, Is.EqualTo(code));
            Assert.That(candidate.SubjectName, Is.EqualTo(name));
            Assert.That(AdminManageService.HasSubjectConflict(subjects, candidate), Is.True);
        }

        private static model_Result<Subject> Prepare(string code, string name)
        {
            return AdminManageService.PrepareNewSubject(
                new AdminSubjectCreateInputModel { SubjectCode = code, SubjectName = name },
                new UserSessionModel { Role = UserRole.Admin });
        }
    }
}
