using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Lessons;

namespace itexam_v2.Services.Lessons
{
    public interface IStudentLessonNoteService
    {
        Task<model_Result<StudentLessonNoteListViewModel>> GetNotesAsync(
            UserSessionModel currentUser,
            int? lessonId = null,
            string query = null);

        Task<model_Result<StudentLessonNoteItemViewModel>> SaveNoteAsync(
            SaveStudentLessonNoteInputModel input,
            UserSessionModel currentUser);

        Task<model_Result<bool>> DeleteNoteAsync(int noteId, UserSessionModel currentUser);
    }

    /// <summary>
    /// Quản lý ghi chú bài học cá nhân của học sinh (nhiều ghi chú ngắn có tiêu đề/nội dung, tìm kiếm theo từ khóa).
    /// </summary>
    public class StudentLessonNoteService : IStudentLessonNoteService
    {
        internal const int MaxNotesPerLesson = 50;
        internal const int MaxTitleLength = 200;
        internal const int MaxContentLength = 2000;

        private readonly ItExamDbContext _db;
        private readonly IClock _clock;

        public StudentLessonNoteService(ItExamDbContext db, IClock clock = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _clock = clock ?? SystemClock.Instance;
        }

        public async Task<model_Result<StudentLessonNoteListViewModel>> GetNotesAsync(
            UserSessionModel currentUser,
            int? lessonId = null,
            string query = null)
        {
            if (currentUser == null || !currentUser.IsStudent || currentUser.UserId <= 0)
            {
                return model_Result<StudentLessonNoteListViewModel>.Fail("Chỉ tài khoản Học sinh mới có thể xem ghi chú cá nhân.");
            }

            int studentId = currentUser.UserId;
            var accessibleLessons = LessonScope.OpenForStudent(_db.Lessons.AsNoTracking(), currentUser);

            IQueryable<StudentLessonNote> notesQuery = _db.StudentLessonNotes
                .AsNoTracking()
                .Where(n => n.StudentId == studentId);

            if (lessonId.HasValue && lessonId.Value > 0)
            {
                int targetLessonId = lessonId.Value;
                notesQuery = notesQuery.Where(n => n.LessonId == targetLessonId);
            }

            var rawNotes = await (from n in notesQuery
                                  join l in accessibleLessons on n.LessonId equals l.Id
                                  orderby n.UpdatedAtUtc descending, n.Id descending
                                  select new StudentLessonNoteItemViewModel
                                  {
                                      Id = n.Id,
                                      LessonId = n.LessonId,
                                      LessonOrderIndex = l.OrderIndex,
                                      LessonTitle = l.Title,
                                      Title = n.Title,
                                      Content = n.Content,
                                      CreatedAtUtc = n.CreatedAtUtc,
                                      UpdatedAtUtc = n.UpdatedAtUtc
                                  }).ToListAsync();

            var filtered = FilterNotesByKeyword(rawNotes, query);
            foreach (var note in filtered) MapKnownUtcNoteTimestamps(note);

            return model_Result<StudentLessonNoteListViewModel>.Success(new StudentLessonNoteListViewModel
            {
                Query = query?.Trim() ?? string.Empty,
                LessonId = lessonId,
                TotalCount = rawNotes.Count,
                Items = filtered
            });
        }

        public async Task<model_Result<StudentLessonNoteItemViewModel>> SaveNoteAsync(
            SaveStudentLessonNoteInputModel input,
            UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsStudent || currentUser.UserId <= 0)
            {
                return model_Result<StudentLessonNoteItemViewModel>.Fail("Chỉ tài khoản Học sinh mới có thể lưu ghi chú bài học.");
            }

            string validationError = ValidateInput(input, out string title, out string content);
            if (validationError != null)
            {
                return model_Result<StudentLessonNoteItemViewModel>.Fail(validationError);
            }

            var lesson = await LessonScope.OpenForStudent(_db.Lessons.AsNoTracking(), currentUser)
                .FirstOrDefaultAsync(l => l.Id == input.LessonId);
            if (lesson == null)
            {
                return model_Result<StudentLessonNoteItemViewModel>.Fail("Bài học không tồn tại hoặc không thuộc khối lớp của em.");
            }

            int studentId = currentUser.UserId;
            DateTime nowUtc = VerifiedUtcInstant.FromClock(_clock);
            StudentLessonNote note;

            if (input.Id.HasValue && input.Id.Value > 0)
            {
                int noteId = input.Id.Value;
                note = await _db.StudentLessonNotes
                    .FirstOrDefaultAsync(n => n.Id == noteId && n.StudentId == studentId && n.LessonId == lesson.Id);
                if (note == null)
                {
                    return model_Result<StudentLessonNoteItemViewModel>.Fail("Không tìm thấy ghi chú cần chỉnh sửa.");
                }

                note.Title = title;
                note.Content = content;
                note.UpdatedAtUtc = nowUtc;
            }
            else
            {
                int existingCount = await _db.StudentLessonNotes
                    .CountAsync(n => n.StudentId == studentId && n.LessonId == lesson.Id);
                if (existingCount >= MaxNotesPerLesson)
                {
                    return model_Result<StudentLessonNoteItemViewModel>.Fail($"Mỗi bài học tối đa {MaxNotesPerLesson} ghi chú ngắn. Em hãy sửa hoặc xóa bớt ghi chú cũ.");
                }

                note = new StudentLessonNote
                {
                    StudentId = studentId,
                    LessonId = lesson.Id,
                    Title = title,
                    Content = content,
                    CreatedAtUtc = nowUtc,
                    UpdatedAtUtc = nowUtc
                };
                _db.StudentLessonNotes.Add(note);
            }

            await _db.SaveChangesAsync();

            return model_Result<StudentLessonNoteItemViewModel>.Success(MapKnownUtcNoteTimestamps(new StudentLessonNoteItemViewModel
            {
                Id = note.Id,
                LessonId = lesson.Id,
                LessonOrderIndex = lesson.OrderIndex,
                LessonTitle = lesson.Title,
                Title = note.Title,
                Content = note.Content,
                CreatedAtUtc = note.CreatedAtUtc,
                UpdatedAtUtc = note.UpdatedAtUtc
            }), "Đã lưu ghi chú bài học.");
        }

        // Provenance-specific mapping: StudentLessonNotes.CreatedAtUtc/UpdatedAtUtc
        // were introduced as UTC-only datetime2 columns; all app writers use UTC.
        // SQL materialization loses Kind. Restore it here for wire/display only; never
        // mutate entities or apply this rule to unsuffixed/legacy timestamps.
        private static StudentLessonNoteItemViewModel MapKnownUtcNoteTimestamps(StudentLessonNoteItemViewModel note)
        {
            note.CreatedAtUtc = KnownNoteUtc(note.CreatedAtUtc);
            note.UpdatedAtUtc = KnownNoteUtc(note.UpdatedAtUtc);
            note.CreatedAtIsoUtc = note.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture);
            note.UpdatedAtIsoUtc = note.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture);
            return note;
        }

        private static DateTime KnownNoteUtc(DateTime value)
        {
            if (value.Kind == DateTimeKind.Local)
                throw new ArgumentException("Note timestamp writer must use UTC.", nameof(value));
            return value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }

        public async Task<model_Result<bool>> DeleteNoteAsync(int noteId, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsStudent || currentUser.UserId <= 0)
            {
                return model_Result<bool>.Fail("Chỉ tài khoản Học sinh mới có thể xóa ghi chú cá nhân.");
            }

            if (noteId <= 0)
            {
                return model_Result<bool>.Fail("Ghi chú không hợp lệ.");
            }

            int studentId = currentUser.UserId;
            var note = await _db.StudentLessonNotes
                .FirstOrDefaultAsync(n => n.Id == noteId && n.StudentId == studentId);
            if (note == null)
            {
                return model_Result<bool>.Fail("Không tìm thấy ghi chú hoặc em không có quyền xóa.");
            }

            _db.StudentLessonNotes.Remove(note);
            await _db.SaveChangesAsync();
            return model_Result<bool>.Success(true, "Đã xóa ghi chú.");
        }

        internal static string ValidateInput(SaveStudentLessonNoteInputModel input, out string title, out string content)
        {
            title = null;
            content = null;

            if (input == null || input.LessonId <= 0)
            {
                return "Thông tin bài học không hợp lệ.";
            }

            title = (input.Title ?? string.Empty).Trim();
            content = (input.Content ?? string.Empty).Trim();

            if (title.Length == 0)
            {
                return "Vui lòng nhập tiêu đề ngắn cho ghi chú.";
            }

            if (title.Length > MaxTitleLength)
            {
                return $"Tiêu đề ghi chú không vượt quá {MaxTitleLength} ký tự.";
            }

            if (content.Length == 0)
            {
                return "Vui lòng nhập nội dung ghi chú.";
            }

            if (content.Length > MaxContentLength)
            {
                return $"Nội dung ghi chú không vượt quá {MaxContentLength} ký tự.";
            }

            return null;
        }

        internal static List<StudentLessonNoteItemViewModel> FilterNotesByKeyword(
            IList<StudentLessonNoteItemViewModel> notes,
            string query)
        {
            var list = notes ?? new List<StudentLessonNoteItemViewModel>();
            if (string.IsNullOrWhiteSpace(query))
            {
                return list.ToList();
            }

            string normalizedQuery = NormalizeForSearch(query);
            string[] tokens = normalizedQuery.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                return list.ToList();
            }

            return list.Where(item =>
            {
                string haystack = NormalizeForSearch(
                    (item.Title ?? string.Empty) + " " +
                    (item.Content ?? string.Empty) + " " +
                    (item.LessonTitle ?? string.Empty));
                return tokens.All(t => haystack.Contains(t));
            }).ToList();
        }

        internal static string NormalizeForSearch(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;

            string decomposed = text.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            bool lastWasSpace = true;

            for (int i = 0; i < decomposed.Length; i++)
            {
                char ch = decomposed[i];
                if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                {
                    continue;
                }

                if (ch == 'đ' || ch == 'Đ')
                {
                    ch = 'd';
                }
                else
                {
                    ch = char.ToLowerInvariant(ch);
                }

                if (char.IsWhiteSpace(ch))
                {
                    if (!lastWasSpace)
                    {
                        sb.Append(' ');
                        lastWasSpace = true;
                    }
                }
                else
                {
                    sb.Append(ch);
                    lastWasSpace = false;
                }
            }

            return sb.ToString().Trim();
        }
    }
}
