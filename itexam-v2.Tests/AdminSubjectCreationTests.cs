using System.Linq;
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

        [TestCase(12)]
        [TestCase(null)]
        public void SchoolAndSystemAdminsCanPrepareAnActiveSubject(int? schoolId)
        {
            var result = AdminManageService.PrepareNewSubject(
                new AdminSubjectCreateInputModel { SubjectCode = " tieng_anh ", SubjectName = " Tiếng Anh " },
                new UserSessionModel { Role = UserRole.Admin, SchoolId = schoolId });

            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Data.SubjectCode, Is.EqualTo("TIENG_ANH"));
            Assert.That(result.Data.SubjectName, Is.EqualTo("Tiếng Anh"));
            Assert.That(result.Data.IsActive, Is.True);
        }

        [TestCase(null)]
        [TestCase(UserRole.Teacher)]
        [TestCase(UserRole.Student)]
        public void NonAdminsCannotCreateSubjects(UserRole? role)
        {
            var user = role.HasValue ? new UserSessionModel { Role = role.Value, SchoolId = 12 } : null;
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

        [TestCase(" anh ", "Ngoại ngữ", true)]
        [TestCase("EN", " TIẾNG ANH ", true)]
        [TestCase("TOAN", "Toán học", false)]
        public void GlobalCatalogRejectsDuplicateCodesAndNamesEvenForInactiveSubjects(string code, string name, bool expected)
        {
            var subjects = new[]
            {
                new Subject { SubjectCode = "Anh", SubjectName = "Tiếng Anh", IsActive = false }
            }.AsQueryable();

            Assert.That(AdminManageService.FindSubjectConflicts(subjects, Prepare(code, name).Data).Any(), Is.EqualTo(expected));
        }

        private static model_Result<Subject> Prepare(string code, string name)
        {
            return AdminManageService.PrepareNewSubject(
                new AdminSubjectCreateInputModel { SubjectCode = code, SubjectName = name },
                new UserSessionModel { Role = UserRole.Admin, SchoolId = 12 });
        }
    }
}
