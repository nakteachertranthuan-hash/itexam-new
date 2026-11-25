using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Admin;
using NUnit.Framework;

namespace ItExam.Tests
{
    [TestFixture]
    public class AdminDeletionTests
    {
        [Test]
        public void ClassOperationsRequireAnAdminInTheSameSchoolOrASystemAdmin()
        {
            Assert.That(AdminManageService.CanManageSchool(Admin(1), 1), Is.True);
            Assert.That(AdminManageService.CanManageSchool(Admin(1), 2), Is.False);
            Assert.That(AdminManageService.CanManageSchool(Admin(null), 2), Is.True);
            Assert.That(AdminManageService.CanManageSchool(new UserSessionModel { Role = UserRole.Teacher, SchoolId = 1 }, 1),
                Is.False);
            Assert.That(AdminManageService.CanManageSchool(null, 1), Is.False);
        }

        [TestCase(UserRole.Student)]
        [TestCase(UserRole.Teacher)]
        public void OnlyAuthorizedAdminsCanDeleteStudentOrTeacherTargets(UserRole role)
        {
            var target = new AppUser { Id = 20, Role = role, SchoolId = 1 };
            Assert.That(AdminManageService.CanDeleteUser(Admin(1), target), Is.True);
            Assert.That(AdminManageService.CanDeleteUser(Admin(2), target), Is.False);
            Assert.That(AdminManageService.CanDeleteUser(Admin(null), target), Is.True);
            Assert.That(AdminManageService.CanDeleteUser(new UserSessionModel { Role = UserRole.Teacher, SchoolId = 1 }, target),
                Is.False);
            target.SchoolId = null;
            Assert.That(AdminManageService.CanDeleteUser(Admin(1), target), Is.False);
        }

        [Test]
        public void SelfAdminAndMissingTargetsCannotBeDeleted()
        {
            var admin = Admin(1);
            Assert.That(AdminManageService.CanDeleteUser(admin,
                new AppUser { Id = admin.UserId, Role = UserRole.Teacher, SchoolId = 1 }), Is.False);
            Assert.That(AdminManageService.CanDeleteUser(admin,
                new AppUser { Id = 20, Role = UserRole.Admin, SchoolId = 1 }), Is.False);
            Assert.That(AdminManageService.CanDeleteUser(admin, null), Is.False);
        }

        [TestCase(false, true)]
        [TestCase(false, false)]
        public void MissingProtectedRecordsAllowDelete(bool hasProtectedRecords, bool isActive)
        {
            Assert.That(AdminManageService.GetProtectedDeletionFailure(hasProtectedRecords, isActive, "dependency"), Is.Null);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ProtectedRecordsBlockDeleteAndOfferLockOnlyForActiveRecord(bool isActive)
        {
            var failure = AdminManageService.GetProtectedDeletionFailure(true, isActive, "dependency");
            Assert.That(failure.IsSuccess, Is.False);
            Assert.That(failure.Data, Is.EqualTo(isActive));
            Assert.That(failure.Message, Is.EqualTo("dependency"));
        }

        [TestCase(true, true, false)]
        [TestCase(false, true, false)]
        [TestCase(true, false, false)]
        [TestCase(false, false, true)]
        public void LockOnlyNeverReopensButManualToggleStillCan(bool isActive, bool lockOnly, bool expected)
        {
            Assert.That(AdminManageService.IsActiveAfterToggle(isActive, lockOnly), Is.EqualTo(expected));
        }

        [TestCase(UserRole.Teacher, true, false)]
        [TestCase(UserRole.Student, false, true)]
        public async Task RecordsFromAFormerRoleStillBlockDeletionAndAllowLock(UserRole currentRole,
            bool studentHistory, bool teachingHistory)
        {
            var user = new AppUser { Role = currentRole, IsActive = true };
            var failure = await AdminManageService.GetUserDeletionHistoryFailureAsync(user,
                () => Task.FromResult(studentHistory), () => Task.FromResult(teachingHistory),
                () => Task.FromResult(false));

            Assert.That(failure, Is.Not.Null);
            Assert.That(failure.IsSuccess, Is.False);
            Assert.That(failure.Data, Is.True);
        }

        private static UserSessionModel Admin(int? schoolId)
        {
            return new UserSessionModel { UserId = 10, Role = UserRole.Admin, SchoolId = schoolId };
        }
    }
}
