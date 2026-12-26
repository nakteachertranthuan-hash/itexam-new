using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web;
using System.Web.Routing;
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
using itexam_v2.Helpers;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using itexam_v2.Models.Lessons;
using itexam_v2.Services.Lessons;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class StudentLessonNoteTests
    {
        private static StudentLessonNoteService CreateServiceWithUninitializedDb()
        {
            var fakeDb = (ItExamDbContext)FormatterServices.GetUninitializedObject(typeof(ItExamDbContext));
            return new StudentLessonNoteService(fakeDb);
        }

        [Test]
        public void FilterNotesByKeyword_MatchesDiacriticInsensitiveMultiWordAcrossTitleContentAndLesson()
        {
            var notes = new List<StudentLessonNoteItemViewModel>
            {
                new StudentLessonNoteItemViewModel
                {
                    Id = 1, LessonId = 10, LessonTitle = "Cấu trúc lặp trong C++",
                    Title = "Vòng lặp for", Content = "Dùng khi biết trước số lần lặp, chú ý điều kiện dừng."
                },
                new StudentLessonNoteItemViewModel
                {
                    Id = 2, LessonId = 11, LessonTitle = "Hàm trong Excel",
                    Title = "Hàm SUMIF", Content = "Tính tổng có điều kiện theo vùng dữ liệu."
                }
            };

            Assert.That(StudentLessonNoteService.FilterNotesByKeyword(notes, null).Count, Is.EqualTo(2));
            Assert.That(StudentLessonNoteService.FilterNotesByKeyword(notes, "vong lap for").Select(x => x.Id).ToList(), Is.EqualTo(new[] { 1 }));
            Assert.That(StudentLessonNoteService.FilterNotesByKeyword(notes, "dieu kien excel").Select(x => x.Id).ToList(), Is.EqualTo(new[] { 2 }));
            Assert.That(StudentLessonNoteService.FilterNotesByKeyword(notes, "vong lap excel"), Is.Empty);
        }

        [Test]
        public void ValidateInput_EnforcesRequiredTitleContentAndMaxLengths()
        {
            Assert.That(StudentLessonNoteService.ValidateInput(null, out _, out _), Is.Not.Null);
            Assert.That(StudentLessonNoteService.ValidateInput(new SaveStudentLessonNoteInputModel { LessonId = 0, Title = "A", Content = "B" }, out _, out _), Is.Not.Null);
            Assert.That(StudentLessonNoteService.ValidateInput(new SaveStudentLessonNoteInputModel { LessonId = 1, Title = "   ", Content = "B" }, out _, out _), Is.Not.Null);
            Assert.That(StudentLessonNoteService.ValidateInput(new SaveStudentLessonNoteInputModel { LessonId = 1, Title = "A", Content = "   " }, out _, out _), Is.Not.Null);
            Assert.That(StudentLessonNoteService.ValidateInput(new SaveStudentLessonNoteInputModel { LessonId = 1, Title = new string('x', 201), Content = "B" }, out _, out _), Is.Not.Null);
            Assert.That(StudentLessonNoteService.ValidateInput(new SaveStudentLessonNoteInputModel { LessonId = 1, Title = "A", Content = new string('y', 2001) }, out _, out _), Is.Not.Null);

            string err = StudentLessonNoteService.ValidateInput(
                new SaveStudentLessonNoteInputModel { LessonId = 1, Title = "  Cú pháp #include <iostream>  ", Content = "  cout << x;  " },
                out string title,
                out string content);
            Assert.That(err, Is.Null);
            Assert.That(title, Is.EqualTo("Cú pháp #include <iostream>"));
            Assert.That(content, Is.EqualTo("cout << x;"));
        }

        [Test]
        public async Task ServiceMethods_RejectNonStudentUsers()
        {
            var svc = CreateServiceWithUninitializedDb();
            var teacher = new UserSessionModel { UserId = 2, Role = UserRole.Teacher, SchoolId = 1 };

            Assert.That((await svc.GetNotesAsync(teacher)).IsSuccess, Is.False);
            Assert.That((await svc.SaveNoteAsync(new SaveStudentLessonNoteInputModel { LessonId = 1, Title = "A", Content = "B" }, teacher)).IsSuccess, Is.False);
            Assert.That((await svc.DeleteNoteAsync(1, teacher)).IsSuccess, Is.False);
        }

        [Test]
        public void SaveNoteInputModel_AllowsAngleBracketsInPlainTextFields()
        {
            var titleProp = typeof(SaveStudentLessonNoteInputModel).GetProperty(nameof(SaveStudentLessonNoteInputModel.Title));
            var contentProp = typeof(SaveStudentLessonNoteInputModel).GetProperty(nameof(SaveStudentLessonNoteInputModel.Content));

            Assert.That(titleProp?.GetCustomAttribute<AllowHtmlAttribute>(), Is.Not.Null);
            Assert.That(contentProp?.GetCustomAttribute<AllowHtmlAttribute>(), Is.Not.Null);
        }

        [Test]
        [NonParallelizable]
        public async Task KnownUtcNoteDatetime2AndMvcWirePreserveInstantWithoutHostLocalShift()
        {
            var configured = Environment.GetEnvironmentVariable("ITEXAM_ATTEMPT_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Set ITEXAM_ATTEMPT_TEST_SQL for private LocalDB.");
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_AttemptRace_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);
            new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient") }).Update();

            DateTime created = new DateTime(2026,12,25,20,15,30,DateTimeKind.Utc).AddTicks(1234567);
            DateTime updated = created.AddMinutes(2).AddTicks(11);
            var student = new UserSessionModel { Role=UserRole.Student, Grade=GradeLevel.Grade6 };
            int lessonId, noteId;
            using(var db = Open(sql.ConnectionString))
            {
                var account=db.Users.Single(u=>u.Username=="hs_khoi6");
                student.UserId=account.Id; student.SchoolId=account.SchoolId; student.ClassId=account.ClassId;
                var lesson=new Lesson { Grade=GradeLevel.Grade6, SchoolId=student.SchoolId,
                    CreatedByUserId=student.UserId, Title="Synthetic clock note fixture", ContentHtml="<p>Fixture</p>",
                    ContentType=LessonContentType.RichText, IsPublished=true };
                db.Lessons.Add(lesson); await db.SaveChangesAsync(); lessonId=lesson.Id;
                var service=new StudentLessonNoteService(db,new NoteClock(created));
                var written=await service.SaveNoteAsync(new SaveStudentLessonNoteInputModel {LessonId=lessonId,
                    Title="Tiếng Việt <literal>", Content="Synthetic note only"},student);
                Assert.That(written.IsSuccess,Is.True,written.Message);
                noteId=written.Data.Id;
                Assert.That(written.Data.CreatedAtUtc.Kind,Is.EqualTo(DateTimeKind.Utc));
                Assert.That(written.Data.CreatedAtIsoUtc,Is.EqualTo(created.ToString("O",CultureInfo.InvariantCulture)));
            }
            using(var db=Open(sql.ConnectionString))
            {
                var raw=await db.StudentLessonNotes.AsNoTracking().SingleAsync(n=>n.Id==noteId);
                Assert.That(raw.CreatedAtUtc.Kind,Is.EqualTo(DateTimeKind.Unspecified), "SQL datetime2 does not carry a time zone.");
                Assert.That(raw.CreatedAtUtc.Ticks,Is.EqualTo(created.Ticks));

                // Characterize the old MVC DateTime behavior on the actual runner. A UTC runner
                // may accidentally appear correct; a Vietnam-host assumption shifts by seven hours.
                var oldWire=MvcWire(new { value=raw.CreatedAtUtc });
                Assert.That(Epoch((string)oldWire["value"]),Is.EqualTo(new DateTimeOffset(raw.CreatedAtUtc.ToUniversalTime()).ToUnixTimeMilliseconds()));
                var vietnam=TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time");
                Assert.That(TimeZoneInfo.ConvertTimeToUtc(raw.CreatedAtUtc,vietnam),Is.EqualTo(created.AddHours(-7)),
                    "Unspecified reinterpretation under UTC+7 loses seven hours.");
                Assert.That(VerifiedUtcInstant.ToVietnamDisplay(created).DateTime,Is.EqualTo(new DateTime(2026,12,26,3,15,30).AddTicks(1234567)));

                // Invalid injected clock cannot write any data; never re-label a Local future writer.
                var invalid=new StudentLessonNoteService(db,new NoteClock(DateTime.SpecifyKind(updated,DateTimeKind.Local)));
                Assert.ThrowsAsync<ArgumentException>(async ()=>await invalid.SaveNoteAsync(new SaveStudentLessonNoteInputModel
                    {Id=noteId,LessonId=lessonId,Title="Must remain",Content="Must remain"},student));
                var unchanged=await db.StudentLessonNotes.AsNoTracking().SingleAsync(n=>n.Id==noteId);
                Assert.That(unchanged.Title,Is.EqualTo("Tiếng Việt <literal>"));
                Assert.That(unchanged.UpdatedAtUtc.Ticks,Is.EqualTo(created.Ticks));

                var update=new StudentLessonNoteService(db,new NoteClock(updated));
                var edited=await update.SaveNoteAsync(new SaveStudentLessonNoteInputModel {Id=noteId,LessonId=lessonId,
                    Title="Tiếng Việt <literal>",Content="Synthetic updated"},student);
                Assert.That(edited.IsSuccess,Is.True,edited.Message);
                Assert.That(edited.Data.CreatedAtUtc.Kind,Is.EqualTo(DateTimeKind.Utc));
                Assert.That(edited.Data.CreatedAtIsoUtc,Is.EqualTo(created.ToString("O",CultureInfo.InvariantCulture)));
                Assert.That(edited.Data.UpdatedAtIsoUtc,Is.EqualTo(updated.ToString("O",CultureInfo.InvariantCulture)));
            }
            using(var db=Open(sql.ConnectionString))
            {
                var raw=await db.StudentLessonNotes.AsNoTracking().SingleAsync(n=>n.Id==noteId);
                Assert.That(raw.CreatedAtUtc.Ticks,Is.EqualTo(created.Ticks));
                Assert.That(raw.UpdatedAtUtc.Ticks,Is.EqualTo(updated.Ticks));
                Assert.That(raw.UpdatedAtUtc.Kind,Is.EqualTo(DateTimeKind.Unspecified));
                var svc=new StudentLessonNoteService(db);
                var result=await svc.GetNotesAsync(student,lessonId,"tieng viet");
                Assert.That(result.IsSuccess,Is.True,result.Message);
                Assert.That(result.Data.TotalCount,Is.EqualTo(1));
                var read=result.Data.Items.Single();
                Assert.That(read.CreatedAtUtc.Kind,Is.EqualTo(DateTimeKind.Utc));
                Assert.That(read.UpdatedAtUtc.Kind,Is.EqualTo(DateTimeKind.Utc));
                Assert.That(read.Content,Is.EqualTo("Synthetic updated"));
                Assert.That(read.CreatedAtIsoUtc,Is.EqualTo(created.ToString("O",CultureInfo.InvariantCulture)));
                Assert.That(read.UpdatedAtIsoUtc,Is.EqualTo(updated.ToString("O",CultureInfo.InvariantCulture)));

                // Actual MVC JsonResult (not Newtonsoft round-trip substitution), with preserved
                // old epoch fields and new explicit ISO strings from the verified DTO mapping.
                var item=(JObject)MvcWire(result)["Data"]["Items"][0];
                Assert.That(Epoch((string)item["CreatedAtUtc"]),Is.EqualTo(new DateTimeOffset(created).ToUnixTimeMilliseconds()));
                Assert.That(Epoch((string)item["UpdatedAtUtc"]),Is.EqualTo(new DateTimeOffset(updated).ToUnixTimeMilliseconds()));
                Assert.That((string)item["CreatedAtIsoUtc"],Is.EqualTo(created.ToString("O",CultureInfo.InvariantCulture)));
                Assert.That((string)item["UpdatedAtIsoUtc"],Is.EqualTo(updated.ToString("O",CultureInfo.InvariantCulture)));

                var other=new UserSessionModel {Role=UserRole.Student,UserId=student.UserId+999999,SchoolId=student.SchoolId,Grade=student.Grade};
                Assert.That((await svc.GetNotesAsync(other,lessonId)).Data.Items,Is.Empty);
                Assert.That((await svc.DeleteNoteAsync(noteId,other)).IsSuccess,Is.False);
                Assert.That((await db.StudentLessonNotes.AsNoTracking().SingleAsync(n=>n.Id==noteId)).UpdatedAtUtc.Ticks,Is.EqualTo(updated.Ticks),
                    "DTO read and serialization never rewrite DB instants.");

                // Export only fixed synthetic timestamps for the native browser gate; no note text,
                // identities, access data, or real records are included.
                File.WriteAllText("arch03-note-wire.json",JsonConvert.SerializeObject(new {
                    createdIso=(string)item["CreatedAtIsoUtc"], updatedIso=(string)item["UpdatedAtIsoUtc"],
                    createdMvc=(string)item["CreatedAtUtc"], updatedMvc=(string)item["UpdatedAtUtc"]
                }));
                TestContext.WriteLine("UTC note datetime2 Kind loss + actual MVC wire + explicit ISO Z and Vietnam display verified; DB ticks unchanged; synthetic only.");
            }
        }

        private sealed class NoteClock : IClock
        {
            internal NoteClock(DateTime value) { UtcNow=value; }
            public DateTime UtcNow { get; }
        }

        private static ItExamDbContext Open(string cs)
        {
            var db=new ItExamDbContext();
            db.Database.Connection.ConnectionString=cs;
            return db;
        }

        private static long Epoch(string wire)
        {
            Assert.That(wire,Does.Match(@"^/Date\(-?\d+\)/$"));
            return long.Parse(wire.Substring(6,wire.Length-8),CultureInfo.InvariantCulture);
        }

        private static JObject MvcWire(object data)
        {
            var context=new NoteHttpContext();
            new JsonResult {Data=data,JsonRequestBehavior=JsonRequestBehavior.AllowGet}
                .ExecuteResult(new ControllerContext(context,new RouteData(),new NoteController()));
            using(var reader=new JsonTextReader(new StringReader(context.Body.ToString())) { DateParseHandling=DateParseHandling.None })
                return JObject.Load(reader);
        }

        private sealed class NoteController : Controller { }
        private sealed class NoteHttpContext : HttpContextBase
        {
            private readonly NoteResponse _response=new NoteResponse();
            public override HttpResponseBase Response => _response;
            internal StringBuilder Body => _response.Body;
        }
        private sealed class NoteResponse : HttpResponseBase
        {
            internal readonly StringBuilder Body=new StringBuilder();
            public override string ContentType {get;set;}
            public override void Write(string value) => Body.Append(value);
        }

        [Test]
        public void LessonController_NoteActions_HaveExpectedSecurityAttributes()
        {
            MethodInfo getMethod = typeof(LessonController).GetMethod(nameof(LessonController.GetNotes));
            Assert.That(getMethod, Is.Not.Null);
            Assert.That(getMethod.GetCustomAttribute<HttpGetAttribute>(), Is.Not.Null);
            Assert.That(getMethod.GetCustomAttribute<ValidateInputAttribute>()?.EnableValidation, Is.False);
            Assert.That(getMethod.GetCustomAttribute<CustomAuthAttribute>()?.VerifyWithDatabase, Is.True);

            MethodInfo saveMethod = typeof(LessonController).GetMethod(nameof(LessonController.SaveNote));
            Assert.That(saveMethod, Is.Not.Null);
            Assert.That(saveMethod.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null);
            Assert.That(saveMethod.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);
            Assert.That(saveMethod.GetCustomAttribute<CustomAuthAttribute>()?.VerifyWithDatabase, Is.True);

            MethodInfo deleteMethod = typeof(LessonController).GetMethod(nameof(LessonController.DeleteNote));
            Assert.That(deleteMethod, Is.Not.Null);
            Assert.That(deleteMethod.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null);
            Assert.That(deleteMethod.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);
            Assert.That(deleteMethod.GetCustomAttribute<CustomAuthAttribute>()?.VerifyWithDatabase, Is.True);
        }
    }
}
