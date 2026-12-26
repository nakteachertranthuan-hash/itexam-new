using System;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Mvc;
using ClosedXML.Excel;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Helpers.Security;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Admin;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class AdminUserImportTests
    {
        [TestCase(true, null)]
        [TestCase(false, "edited@synthetic.test")]
        public void AdminEmailEditIsIgnoredForLinkedAccounts(bool hasGoogleLink, string expectedEmail)
        {
            Assert.That(AdminManageService.EditableAccountEmail("edited@synthetic.test", hasGoogleLink),
                Is.EqualTo(expectedEmail));
        }

        [Test]
        public void LinkedGoogleEmailsIncludeDistinctNonblankAddresses()
        {
            var emails = AdminManageService.NormalizeLinkedGoogleEmails(new[]
            {
                null, " ", " teacher@synthetic.test ", "TEACHER@synthetic.test", "other@synthetic.test"
            });

            Assert.That(emails, Is.EqualTo(new[] { "teacher@synthetic.test", "other@synthetic.test" }));
        }

        [Test]
        public void LinkedGoogleEmailsAreEmptyWithoutAnAddress()
        {
            Assert.That(AdminManageService.NormalizeLinkedGoogleEmails(new string[0]), Is.Empty);
        }

        [TestCase(1, 1, true)]
        [TestCase(1, 2, false)]
        [TestCase(1, null, false)]
        [TestCase(null, 2, true)]
        public void EmailConflictOnlyConfirmedWithinTheAdminsSchool(int? adminSchool, int? conflictSchool, bool confirmed)
        {
            var admin = new UserSessionModel { Role = UserRole.Admin, SchoolId = adminSchool };

            string message = AdminManageService.EmailConflictMessage("x@synthetic.test", conflictSchool, admin);

            if (confirmed)
            {
                Assert.That(message, Does.Contain("x@synthetic.test"));
            }
            else
            {
                Assert.That(message, Is.EqualTo(AdminManageService.UnusableEmailMessage));
                Assert.That(message, Does.Not.Contain("x@synthetic.test"));
            }
        }

        [Test]
        public void TemplateHasTheDataHeaderAndListsTheSchoolsClassesAndSubjects()
        {
            byte[] bytes = Template();

            using (var wb = new XLWorkbook(new MemoryStream(bytes)))
            {
                var data = wb.Worksheet(AdminUserImport.DataSheet);
                Assert.That(Enumerable.Range(1, 6).Select(c => data.Cell(1, c).GetString()), Is.EqualTo(AdminUserImport.Headers));
                Assert.That(data.LastRowUsed().RowNumber(), Is.EqualTo(1), "Tệp mẫu không chứa dòng ví dụ để tránh tạo nhầm tài khoản");
                Assert.That(data.Cell(2, 6).Style.NumberFormat.Format, Is.EqualTo("@"));
                Assert.That(data.Cell(AdminUserImport.MaxRows + 1, 6).Style.NumberFormat.Format, Is.EqualTo("@"));

                string guide = string.Join("|", wb.Worksheet(AdminUserImport.GuideSheet).CellsUsed().Select(c => c.GetString()));
                Assert.That(guide, Does.Contain("THCS A").And.Contain("6A1").And.Contain("TIN").And.Contain("Tin học"));
            }

            var parsed = AdminUserImport.Parse(new MemoryStream(bytes));
            Assert.That(parsed.IsSuccess, Is.False);
            Assert.That(parsed.Message, Does.Contain("chưa có dòng"));
        }

        [TestCase(false, null, "001", 7)]
        [TestCase(true, "000", "001", 7)]
        [TestCase(true, "General", "1", 8)]
        public void ImportMatchesSubjectCodesAsDisplayed(bool numericCell, string format, string expectedCode, int expectedSubjectId)
        {
            using (var wb = new XLWorkbook(new MemoryStream(Template())))
            using (var ms = new MemoryStream())
            {
                var data = wb.Worksheet(AdminUserImport.DataSheet);
                data.Cell(2, 2).SetValue("GV");
                data.Cell(2, 3).SetValue("gv.an");
                data.Cell(2, 4).SetValue("Nguyễn An");
                var subjectCell = data.Cell(2, 6);
                if (numericCell)
                {
                    subjectCell.Style.NumberFormat.Format = format;
                    subjectCell.SetValue(1);
                }
                else
                {
                    subjectCell.SetValue("001");
                }
                wb.SaveAs(ms);
                ms.Position = 0;

                var parsed = AdminUserImport.Parse(ms);
                Assert.That(parsed.IsSuccess, Is.True, parsed.Message);
                var lookup = new AdminImportLookup();
                lookup.AddSubject(7, "001");
                lookup.AddSubject(8, "1");
                AdminUserImport.Validate(parsed.Data, lookup);
                var row = parsed.Data.Single();
                Assert.That(row.SubjectCode, Is.EqualTo(expectedCode));
                Assert.That(row.SubjectId, Is.EqualTo(expectedSubjectId));
                Assert.That(row.IsValid, Is.True);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ImportMatchesCanonicallyEquivalentSubjectCodes(bool decomposedCatalogCode)
        {
            const string nfc = "TIẾNG";
            string nfd = nfc.Normalize(NormalizationForm.FormD);
            var lookup = new AdminImportLookup();
            lookup.AddSubject(7, decomposedCatalogCode ? nfd : nfc);
            var row = new AdminImportRow
            {
                RoleText = "GV", Username = "gv.an", FullName = "Nguyễn An",
                SubjectCode = decomposedCatalogCode ? nfc : nfd
            };

            AdminUserImport.Validate(new[] { row }, lookup);

            Assert.That(row.SubjectId, Is.EqualTo(7));
            Assert.That(row.IsValid, Is.True);
        }

        [Test]
        public void RowsAreValidatedIndividuallyWithDuplicateUsernamesInRed()
        {
            var parsed = AdminUserImport.Parse(Workbook(
                new[] { "1", "HS", "hs.an", "Nguyễn  Văn An", "6a1", "" },
                new[] { "2", "Giáo viên", "gv.binh", "Trần Thị Bình", "", "tin" },
                new[] { "", "", "", "", "", "" },
                new[] { "3", "HS", "existing", "Lê Cũ", "6A1", "" },
                new[] { "4", "HS", "HS.AN", "Trùng Trong Tệp", "6A1", "" },
                new[] { "5", "HS", "hs.lop", "Sai Lớp", "9Z9", "" },
                new[] { "6", "GV", "gv.mon", "Sai Môn", "", "HOA" },
                new[] { "7", "Phụ huynh", "ph.x", "Sai Vai Trò", "", "" },
                new[] { "8", "HS", "có dấu", "", "", "" }));
            Assert.That(parsed.IsSuccess, Is.True, parsed.Message);

            var rows = parsed.Data;
            AdminUserImport.Validate(rows, Lookup());

            Assert.That(rows.Select(r => r.RowNumber), Is.EqualTo(new[] { 2, 3, 5, 6, 7, 8, 9, 10 }), "Dòng trống bị bỏ qua");
            Assert.That(rows[0].IsValid && rows[0].Role == UserRole.Student && rows[0].ClassId == 61, Is.True);
            Assert.That(rows[0].FullName, Is.EqualTo("Nguyễn Văn An"));
            Assert.That(rows[1].IsValid && rows[1].Role == UserRole.Teacher && rows[1].SubjectId == 7 && rows[1].ClassId == null, Is.True);
            Assert.That(rows[2].Errors.Single(), Does.Contain("\"existing\" đã tồn tại"));
            Assert.That(rows[3].Errors.Single(), Does.Contain("trùng với dòng 2"));
            Assert.That(rows[4].Errors.Single(), Does.Contain("Lớp \"9Z9\""));
            Assert.That(rows[5].Errors.Single(), Does.Contain("Mã môn \"HOA\""));
            Assert.That(rows[6].Errors.Single(), Does.Contain("Vai trò"));
            Assert.That(rows[7].Errors, Has.Count.EqualTo(3));

            var results = rows.Select(AdminUserImport.ToResult).ToList();
            Assert.That(results.Count(r => r.Status == "valid"), Is.EqualTo(2));
            Assert.That(results.Count(r => r.Status == "error"), Is.EqualTo(6));
            Assert.That(results.All(r => r.ActivationCode == null), Is.True, "Xem trước không tạo mã kích hoạt");
        }

        [Test]
        public void ClassesFromAnotherSchoolOrYearAreNotInTheLookup()
        {
            var lookup = new AdminImportLookup();
            lookup.AddClass(61, "6A1");
            lookup.AddClass(62, " 6a1 ");
            var rows = AdminUserImport.Parse(Workbook(new[] { "1", "HS", "hs.an", "An", "6A1", "" })).Data;

            AdminUserImport.Validate(rows, lookup);

            Assert.That(rows[0].Errors.Single(), Does.Contain("nhiều lớp"));
        }

        [Test]
        public void MalformedFilesAreRejected()
        {
            Assert.That(AdminUserImport.Parse(new MemoryStream(new byte[] { 1, 2, 3, 4 })).IsSuccess, Is.False);

            using (var wb = new XLWorkbook())
            using (var ms = new MemoryStream())
            {
                var ws = wb.Worksheets.Add("Sheet1");
                ws.Cell(1, 1).Value = "Username";
                ws.Cell(2, 1).Value = "hs.an";
                wb.SaveAs(ms);
                var parsed = AdminUserImport.Parse(new MemoryStream(ms.ToArray()));
                Assert.That(parsed.IsSuccess, Is.False);
                Assert.That(parsed.Message, Does.Contain("không đúng mẫu"));
            }
        }

        [Test]
        public void HighlyCompressedWorkbooksAreRejectedBeforeLoading()
        {
            using (var ms = new MemoryStream())
            {
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
                using (var entry = zip.CreateEntry("xl/worksheets/sheet1.xml").Open())
                {
                    var chunk = new byte[1024 * 1024];
                    for (long written = 0; written <= AdminUserImport.MaxUncompressedBytes; written += chunk.Length)
                        entry.Write(chunk, 0, chunk.Length);
                }
                Assert.That(ms.Length, Is.LessThan(AdminUserImport.MaxFileBytes));

                var parsed = AdminUserImport.Parse(new MemoryStream(ms.ToArray()));

                Assert.That(parsed.IsSuccess, Is.False);
                Assert.That(parsed.Message, Does.Contain("quá lớn"));
            }
        }

        [Test]
        public void ActivationCodesWorkbookKeepsUsernamesAsText()
        {
            var bytes = AdminUserImport.BuildActivationCodesWorkbook(new[]
            {
                new AdminImportRowResult { Username = "001234", FullName = "Nguyễn An", Role = "Học sinh", ClassOrSubject = "6A1", ActivationCode = "23456-78923" }
            });

            using (var wb = new XLWorkbook(new MemoryStream(bytes)))
            {
                var ws = wb.Worksheet(1);
                Assert.That(ws.Cell(2, 1).DataType, Is.EqualTo(XLDataType.Text));
                Assert.That(ws.Cell(2, 1).GetString(), Is.EqualTo("001234"));
                Assert.That(ws.Cell(2, 1).Style.NumberFormat.Format, Is.EqualTo("@"));
                Assert.That(ws.Cell(2, 5).GetString(), Is.EqualTo("23456-78923"));
            }
        }

        [Test]
        public void RowLimitIsEnforced()
        {
            var rows = Enumerable.Range(1, AdminUserImport.MaxRows + 1)
                .Select(i => new[] { i.ToString(), "HS", "hs" + i, "HS " + i, "6A1", "" }).ToArray();

            var parsed = AdminUserImport.Parse(Workbook(rows));

            Assert.That(parsed.IsSuccess, Is.False);
            Assert.That(parsed.Message, Does.Contain(AdminUserImport.MaxRows.ToString()));
        }

        [Test]
        public void GeneratedEmailsUseTheRolePrefixAndEightDigits()
        {
            Assert.That(AdminUserImport.GenerateEmail(UserRole.Student), Does.Match(@"^nak\.hs\.\d{8}@itexam\.online$"));
            Assert.That(AdminUserImport.GenerateEmail(UserRole.Teacher), Does.Match(@"^nak\.gv\.\d{8}@itexam\.online$"));
        }

        [TestCase(1, 2, 1)]
        [TestCase(1, null, 1)]
        [TestCase(null, 2, 2)]
        [TestCase(null, null, null)]
        public void SchoolAdminsCanOnlyImportIntoTheirOwnSchool(int? adminSchool, int? requested, int? expected)
        {
            var admin = new UserSessionModel { Role = UserRole.Admin, SchoolId = adminSchool };
            Assert.That(AdminUserImportService.ResolveSchoolId(admin, requested), Is.EqualTo(expected));
            Assert.That(AdminUserImportService.ResolveSchoolId(new UserSessionModel { Role = UserRole.Teacher, SchoolId = 1 }, 1), Is.Null);
        }

        [Test]
        public async Task ExecuteImportWithoutSessionReturnsAnExpirationMessage()
        {
            using (var controller = new AdminManageController())
            {
                var response = await controller.ExecuteImportUsers(null, null, null);
                var result = (model_Result<Guid>)response.Data;

                Assert.That(result.IsSuccess, Is.False);
                Assert.That(result.Message, Does.Contain("Phiên đăng nhập đã hết hạn"));
            }
        }

        [TestCase("PreviewImportUsers")]
        [TestCase("ExecuteImportUsers")]
        public void ImportPostsRequireAntiForgeryAndAdmin(string action)
        {
            var method = typeof(AdminManageController).GetMethod(action);
            Assert.That(method.GetCustomAttributes(typeof(HttpPostAttribute), true), Is.Not.Empty);
            Assert.That(method.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), true), Is.Not.Empty);
            Assert.That(Roles(typeof(AdminManageController)), Is.EqualTo(new[] { UserRole.Admin }));
        }

        [Test]
        public void MaximumSizeImportBatchesPreserveEveryRowInOrder()
        {
            var rows = Enumerable.Range(1, AdminUserImport.MaxRows).ToArray();
            var batches = AdminUserImportService.Batches(rows).ToArray();
            Assert.That(batches.Length, Is.EqualTo(20));
            Assert.That(batches.SelectMany(b => b), Is.EqualTo(rows));
        }

        [Test]
        public void ConcurrentImportOnlyReusesTheSameWorkbookDestinationAndSession()
        {
            var owner = new UserSessionModel { UserId = 1, Role = UserRole.Admin, SecurityStamp = "synthetic-stamp-1" };
            var upload = new AdminUserImportUpload(new byte[] { 1, 2 }, 10, "2026-2027");
            var job = new AdminUserImportJob(owner, "session-1", upload);
            var duplicate = job.HandleConcurrentStart(owner, "session-1",
                new AdminUserImportUpload(new byte[] { 1, 2 }, 10, " 2026-2027 "));
            Assert.That(duplicate.IsSuccess, Is.True);
            Assert.That(duplicate.Data, Is.EqualTo(job.Id));

            foreach (var other in new[] {
                new AdminUserImportUpload(new byte[] { 1, 3 }, 10, "2026-2027"),
                new AdminUserImportUpload(new byte[] { 1, 2 }, 11, "2026-2027"),
                new AdminUserImportUpload(new byte[] { 1, 2 }, 10, "2027-2028") })
            {
                var refused = job.HandleConcurrentStart(owner, "session-1", other);
                Assert.That(refused.IsSuccess, Is.False);
                Assert.That(refused.Message, Does.Contain("Vui lòng chờ"));
                Assert.That(refused.Data, Is.EqualTo(Guid.Empty));
            }
            Assert.That(job.HandleConcurrentStart(owner, "session-2", upload).IsSuccess, Is.False);
            owner.SecurityStamp = "synthetic-stamp-2";
            Assert.That(job.HandleConcurrentStart(owner, "session-1", upload).IsSuccess, Is.False,
                "A new authenticated session must not attach to old upload data even if ASP.NET reuses its session ID.");
        }

        [Test]
        public void ImportProgressKeepsPartialResultsWithinTheOwnersSessionAndSchool()
        {
            var owner = new UserSessionModel { UserId = 1, Role = UserRole.Admin, SchoolId = 10, SecurityStamp = "synthetic-stamp-1" };
            var job = new AdminUserImportJob(owner, "session-1");
            Assert.That(typeof(AdminManageController).GetMethod("ImportUsersProgress").IsDefined(typeof(HttpGetAttribute), true), Is.True);
            Assert.That(Roles(typeof(AdminManageController)), Is.EqualTo(new[] { UserRole.Admin }));
            Assert.That(job.IsOwnedBy(owner, "session-1"), Is.True);
            Assert.That(job.IsOwnedBy(owner, "session-2"), Is.False);
            Assert.That(job.IsOwnedBy(new UserSessionModel { UserId = 2, Role = UserRole.Admin, SchoolId = 10 }, "session-1"), Is.False);
            owner.SchoolId = 11;
            Assert.That(job.IsOwnedBy(owner, "session-1"), Is.False);
            owner.SchoolId = 10;
            owner.SecurityStamp = "synthetic-stamp-2";
            Assert.That(job.IsOwnedBy(owner, "session-1"), Is.False);
            owner.SecurityStamp = null;
            Assert.That(job.IsOwnedBy(owner, "session-1"), Is.False);
            owner.SecurityStamp = "synthetic-stamp-1";
            owner.Role = UserRole.Teacher;
            Assert.That(job.IsOwnedBy(owner, "session-1"), Is.False);
            owner.Role = UserRole.Admin;
            Assert.That(job.IsOwnedBy(owner, "session-1"), Is.True);

            job.Report(1, 3, 1, 0);
            var snapshot = job.Progress;
            var data = new AdminImportResultViewModel { TotalRows = 3, CreatedRows = 1, ErrorRows = 1 };
            data.Rows.Add(new AdminImportRowResult { Status = "created", ActivationCode = "example-code" });
            data.Rows.Add(new AdminImportRowResult { Status = "error" });
            job.Complete(model_Result<AdminImportResultViewModel>.Fail("Interrupted", data));

            Assert.That(snapshot.Processed, Is.EqualTo(1));
            Assert.That(snapshot.Result, Is.Null);
            Assert.That(job.Progress.Processed, Is.EqualTo(2));
            Assert.That(job.Progress.Total, Is.EqualTo(3));
            Assert.That(job.Progress.Created, Is.EqualTo(1));
            Assert.That(job.Progress.Errors, Is.EqualTo(1));
            Assert.That(job.Result.IsSuccess, Is.False);
            Assert.That(job.Result.Data.Rows[0].ActivationCode, Is.EqualTo("example-code"));
        }

        [Test]
        public async Task ImportAtRowLimitReportsProgressAndPreservesPerRowErrors()
        {
            var configured = Environment.GetEnvironmentVariable("ITEXAM_USER_IMPORT_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured))
                Assert.Ignore("Set ITEXAM_USER_IMPORT_TEST_SQL for a fresh local SQL Server database.");
            var sql = new SqlConnectionStringBuilder(configured);
            bool isPrivateLocalDb = string.Equals(sql.DataSource, @"(localdb)\ITExam_CI", StringComparison.OrdinalIgnoreCase)
                && sql.IntegratedSecurity;
            bool isLoopback = sql.DataSource.StartsWith("127.0.0.1,", StringComparison.Ordinal)
                && int.TryParse(sql.DataSource.Substring("127.0.0.1,".Length), out int port)
                && port > 0 && port <= 65535;
            Assert.That(isPrivateLocalDb || isLoopback, Is.True, "SQL test database must be local.");
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_UserImport_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);

            new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient")
            }).Update();

            using (var db = new ItExamDbContext())
            {
                db.Database.Connection.ConnectionString = sql.ConnectionString;
                var school = await db.Schools.SingleAsync();
                var target = await db.Classes.FirstAsync(c => c.SchoolId == school.Id && c.IsActive);
                string prefix = "bulk." + Guid.NewGuid().ToString("N") + ".";
                var owner = new UserSessionModel { Role = UserRole.Admin, SchoolId = school.Id };
                var job = new AdminUserImportJob(owner, "test");
                var rows = Enumerable.Range(1, AdminUserImport.MaxRows).Select(i =>
                    new[] { i.ToString(), "HS", prefix + i, "Student " + i, i == 2 ? "" : target.ClassName, "" }).ToArray();
                int previous = -1;
                using (var file = Workbook(rows))
                {
                    var racedUsername = prefix + "3";
                    var result = await new AdminUserImportService(db).ExecuteAsync(file, "bulk.xlsx", school.Id, target.SchoolYear,
                        owner, (processed, total, created, errors) =>
                        {
                            if (processed == 0)
                            {
                                using (var concurrent = new ItExamDbContext())
                                {
                                    concurrent.Database.Connection.ConnectionString = sql.ConnectionString;
                                    concurrent.Users.Add(new AppUser { Username = racedUsername, FullName = "Concurrent student",
                                        Email = racedUsername + "@example.test", Role = UserRole.Student, SchoolId = school.Id, ClassId = target.Id });
                                    concurrent.SaveChanges();
                                }
                            }
                            Assert.That(processed, Is.GreaterThan(previous));
                            Assert.That(total, Is.EqualTo(AdminUserImport.MaxRows));
                            Assert.That(processed, Is.EqualTo(created + errors));
                            previous = processed;
                            job.Report(processed, total, created, errors);
                        }, CancellationToken.None);
                    Assert.That(result.IsSuccess, Is.True, result.Message);
                    Assert.That(result.Data.CreatedRows, Is.EqualTo(AdminUserImport.MaxRows - 2));
                    Assert.That(result.Data.Rows[1].Message, Does.Contain("phải có lớp"));
                    Assert.That(result.Data.Rows[2].Message, Does.Contain("đã tồn tại"));
                    Assert.That(result.Data.Rows[2].ActivationCode, Is.Null);
                    Assert.That(result.Data.ActivationCodesXlsxBase64, Is.Not.Empty);
                    Assert.That(job.Progress.Processed, Is.EqualTo(AdminUserImport.MaxRows));
                    var user = await db.Users.SingleAsync(u => u.Username == prefix + "1");
                    Assert.That(AccountActivation.RequiresActivation(user), Is.True);
                    Assert.That(PasswordHasherHelper.VerifyPassword(AccountActivation.Normalize(result.Data.Rows[0].ActivationCode),
                        user.ActivationCodeHash), Is.True, "The fallback row's exported code must match its stored hash.");
                    var bulkUser = await db.Users.SingleAsync(u => u.Username == prefix + "51");
                    Assert.That(bulkUser.ClassId, Is.EqualTo(target.Id));
                    Assert.That(bulkUser.SchoolId, Is.EqualTo(school.Id));
                    Assert.That(bulkUser.Role, Is.EqualTo(UserRole.Student));
                    Assert.That(bulkUser.IsActive, Is.True);
                    Assert.That(bulkUser.SecurityStamp, Is.Not.Empty);
                    Assert.That(bulkUser.SubjectId, Is.Null);
                    Assert.That(PasswordHasherHelper.VerifyPassword(AccountActivation.Normalize(result.Data.Rows[50].ActivationCode),
                        bulkUser.ActivationCodeHash), Is.True, "The bulk-inserted row's exported code must match its stored hash.");
                    Assert.That(await db.Users.CountAsync(u => u.Username.StartsWith(prefix) && u.Username != racedUsername), Is.EqualTo(result.Data.CreatedRows));
                }
            }
        }

        [TestCase(typeof(PracticeController))]
        [TestCase(typeof(LessonController))]
        [TestCase(typeof(ExamController))]
        [TestCase(typeof(TeacherExamController))]
        [TestCase(typeof(TeacherDashboardController))]
        public void AdminsCannotReachTeacherOrStudentControllers(Type controller)
        {
            var attributes = controller.GetCustomAttributes(typeof(CustomAuthAttribute), true)
                .Concat(controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .SelectMany(m => m.GetCustomAttributes(typeof(CustomAuthAttribute), true)))
                .Cast<CustomAuthAttribute>()
                .ToList();

            Assert.That(attributes, Is.Not.Empty);
            Assert.That(attributes.SelectMany(Roles), Has.None.EqualTo(UserRole.Admin));
        }

        private static UserRole[] Roles(Type controller)
        {
            return controller.GetCustomAttributes(typeof(CustomAuthAttribute), true).Cast<CustomAuthAttribute>().SelectMany(Roles).ToArray();
        }

        private static UserRole[] Roles(CustomAuthAttribute attribute)
        {
            return (UserRole[])typeof(CustomAuthAttribute).GetField("_allowedRoles", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(attribute);
        }

        private static AdminImportLookup Lookup()
        {
            var lookup = new AdminImportLookup();
            lookup.AddClass(61, "6A1");
            lookup.AddClass(71, "7A1");
            lookup.AddSubject(7, "TIN");
            lookup.ExistingUsernames.Add("EXISTING");
            return lookup;
        }

        private static byte[] Template()
        {
            return AdminUserImport.BuildTemplate("THCS A", "2026-2027",
                new[] { new AdminImportTemplateClass { ClassName = "6A1", Grade = "6", SchoolYear = "2026-2027" } },
                new[] { new AdminImportTemplateSubject { SubjectCode = "TIN", SubjectName = "Tin học" } });
        }

        private static Stream Workbook(params string[][] rows)
        {
            using (var wb = new XLWorkbook(new MemoryStream(Template())))
            {
                var ws = wb.Worksheet(AdminUserImport.DataSheet);
                for (int r = 0; r < rows.Length; r++)
                    for (int c = 0; c < rows[r].Length; c++)
                        ws.Cell(r + 2, c + 1).SetValue(rows[r][c]);
                var ms = new MemoryStream();
                wb.SaveAs(ms);
                ms.Position = 0;
                return ms;
            }
        }
    }
}
