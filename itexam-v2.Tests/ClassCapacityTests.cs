using System;
using System.ComponentModel.DataAnnotations;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Data;
using itexam_v2.Helpers.Session;
using itexam_v2.Migrations;
using itexam_v2.Models.Admin;
using itexam_v2.Models.Auth;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class ClassCapacityTests
    {
        [Test]
        public void ClassCapacityDefaultsTo35AndMustBePositive()
        {
            Assert.That(new SchoolClass().MaxStudents, Is.EqualTo(35));
            var input = new AdminClassUpsertInputModel { MaxStudents = 0 };
            var context = new ValidationContext(input) { MemberName = nameof(input.MaxStudents) };
            Assert.That(Validator.TryValidateProperty(input.MaxStudents, context, null), Is.False);
            Assert.That(new AdminClassUpsertInputModel().MaxStudents, Is.EqualTo(35));
            Assert.That(Validator.TryValidateProperty(1, context, null), Is.True);
        }

        [Test]
        public void SchoolYearStartsOnAugustFirst()
        {
            Assert.That(SchoolClass.GetSchoolYear(new DateTime(2026, 7, 31)), Is.EqualTo("2025-2026"));
            Assert.That(SchoolClass.GetSchoolYear(new DateTime(2026, 8, 1)), Is.EqualTo("2026-2027"));
        }

        [Test]
        public void LegacyRegistrationRedirectsToLoginWithGoogleInstructions()
        {
            using (var controller = new AccountController())
            {
                var route = (RedirectToRouteResult)controller.Register();
                Assert.That(route.RouteValues["action"], Is.EqualTo("Login"));
                Assert.That(controller.TempData["RegistrationNotice"], Does.Contain("Google"));
            }
        }

        [Test]
        public async Task OnlyOneStudentCanJoinTheLastSeatOnSeparateConnections()
        {
            var configured = Environment.GetEnvironmentVariable("ITEXAM_CLASS_CAP_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured))
                Assert.Ignore("Set ITEXAM_CLASS_CAP_TEST_SQL for a fresh local SQL Server database.");

            var sql = new SqlConnectionStringBuilder(configured);
            bool isPrivateLocalDb = string.Equals(sql.DataSource, @"(localdb)\ITExam_CI", StringComparison.OrdinalIgnoreCase)
                && sql.IntegratedSecurity;
            bool isLoopback = sql.DataSource.StartsWith("127.0.0.1,", StringComparison.Ordinal)
                && int.TryParse(sql.DataSource.Substring("127.0.0.1,".Length), out int port)
                && port > 0 && port <= 65535;
            Assert.That(isPrivateLocalDb || isLoopback, Is.True, "SQL test database must be local.");
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_ClassCap_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);
            new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient")
            }).Update();

            int classId, schoolId, lastYearClassId;
            UserSessionModel[] sessions;
            using (var db = OpenContext(sql.ConnectionString))
            {
                var school = await db.Schools.SingleAsync();
                Assert.That(await db.Classes.AllAsync(c => c.MaxStudents == 35), Is.True);
                var date = DateTime.Now;
                var target = new SchoolClass
                {
                    SchoolId = school.Id, ClassName = "Capacity fixture", Grade = GradeLevel.Grade6,
                    SchoolYear = SchoolClass.GetSchoolYear(date), MaxStudents = 1
                };
                var lastYearClass = new SchoolClass
                {
                    SchoolId = school.Id, ClassName = target.ClassName, Grade = target.Grade,
                    SchoolYear = SchoolClass.GetSchoolYear(date.AddYears(-1))
                };
                db.Classes.AddRange(new[] { target, lastYearClass });
                await db.SaveChangesAsync();
                classId = target.Id;
                schoolId = school.Id;
                lastYearClassId = lastYearClass.Id;

                var eligibleIds = await AccountOrchestratorService.ProfileEnrollmentClasses(db.Classes, schoolId)
                    .Where(c => c.ClassName == target.ClassName).Select(c => c.Id).ToListAsync();
                Assert.That(eligibleIds, Is.EqualTo(new[] { classId }));

                var candidates = new[] { Student("cap-first"), Student("cap-second") };
                var inactive = Student("cap-inactive");
                inactive.IsActive = false;
                inactive.ClassId = classId;
                inactive.SchoolId = schoolId;
                db.Users.AddRange(candidates.Concat(new[] { inactive }));
                await db.SaveChangesAsync();
                sessions = candidates.Select(u => new UserSessionModel
                {
                    UserId = u.Id, Role = UserRole.Student, SecurityStamp = u.SecurityStamp, AuthProvider = AuthProviderType.Google
                }).ToArray();
            }

            using (var db = OpenContext(sql.ConnectionString))
            {
                var service = new AccountOrchestratorService(db, new SessionHelper(),
                    new AuthProviderFactory(), new StudentAuth(sessions[0]));
                var result = await service.CompleteStudentProfileAsync(new CompleteProfileViewModel
                {
                    FullName = "New student", SchoolId = schoolId, ClassId = lastYearClassId
                });
                Assert.That(result.IsSuccess, Is.False);
                Assert.That(result.Message, Does.Contain("năm học hiện tại"));
                Assert.That(await db.Users.AnyAsync(u => u.ClassId == lastYearClassId), Is.False);
            }

            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = sessions.Select(async session =>
            {
                using (var db = OpenContext(sql.ConnectionString))
                {
                    var service = new AccountOrchestratorService(db, new SessionHelper(),
                        new AuthProviderFactory(), new StudentAuth(session));
                    await start.Task;
                    return await service.CompleteStudentProfileAsync(new CompleteProfileViewModel
                    {
                        FullName = "New student", SchoolId = schoolId, ClassId = classId
                    });
                }
            }).ToArray();
            start.SetResult(true);
            var results = await Task.WhenAll(attempts);
            Assert.That(results.Count(r => r.IsSuccess), Is.EqualTo(1));
            Assert.That(results.Single(r => !r.IsSuccess).Message, Does.Contain("đã đủ sĩ số (1/1)"));
            using (var db = OpenContext(sql.ConnectionString))
            {
                Assert.That(await db.Users.CountAsync(u => u.ClassId == classId && u.IsActive && u.Role == UserRole.Student), Is.EqualTo(1));
            }
        }

        private static AppUser Student(string username)
        {
            var user = new AppUser
            {
                Username = username, Email = username + "@example.test", FullName = username,
                Role = UserRole.Student, IsActive = true
            };
            LoginDeviceGuardService.StartSession(user, DateTime.UtcNow);
            return user;
        }

        private static ItExamDbContext OpenContext(string connectionString)
        {
            var db = new ItExamDbContext();
            db.Database.Connection.ConnectionString = connectionString;
            return db;
        }

        private sealed class StudentAuth : IAuthVerificationService
        {
            private readonly UserSessionModel _student;

            public StudentAuth(UserSessionModel student) { _student = student; }

            public Task<model_Result<UserSessionModel>> VerifyActiveSessionAsync(bool forceDbCheck = true, bool requireCompletedProfile = true) =>
                Task.FromResult(model_Result<UserSessionModel>.Success(_student));
        }
    }
}
