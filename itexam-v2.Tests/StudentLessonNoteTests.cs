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
