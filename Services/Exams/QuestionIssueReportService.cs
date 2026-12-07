using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;

namespace itexam_v2.Services.Exams
{
    public interface IQuestionIssueReportService
    {
        Task<model_Result<int>> SubmitReportAsync(
            SubmitQuestionIssueReportInputModel input,
            UserSessionModel student);

        Task<model_Result<QuestionIssueReportListViewModel>> GetReportsForTeacherAsync(
            UserSessionModel currentUser,
            QuestionIssueStatus? statusFilter = null);

        Task<model_Result<QuestionIssueReportItemViewModel>> UpdateReportStatusAsync(
            UpdateQuestionIssueStatusInputModel input,
            UserSessionModel currentUser);
    }

    public class QuestionIssueReportService : IQuestionIssueReportService
    {
        private readonly ItExamDbContext _db;
        private readonly IAccessScopeService _accessScope;

        public QuestionIssueReportService(
            ItExamDbContext db,
            IAccessScopeService accessScope = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _accessScope = accessScope ?? new AccessScopeService(db);
        }

        public async Task<model_Result<int>> SubmitReportAsync(
            SubmitQuestionIssueReportInputModel input,
            UserSessionModel student)
        {
            if (student == null || !student.IsStudent || !student.SchoolId.HasValue)
            {
                return model_Result<int>.Fail("Chỉ học sinh đã đăng nhập hợp lệ mới có thể gửi báo lỗi câu hỏi.");
            }

            if (input == null || input.AttemptId <= 0 || input.QuestionId <= 0)
            {
                return model_Result<int>.Fail("Thông tin câu hỏi báo lỗi không hợp lệ.");
            }

            if (!Enum.IsDefined(typeof(QuestionIssueType), input.IssueType))
            {
                return model_Result<int>.Fail("Loại lỗi không hợp lệ.");
            }

            string description = (input.Description ?? string.Empty).Trim();
            if (description.Length < 5 || description.Length > 1000)
            {
                return model_Result<int>.Fail("Nội dung mô tả lỗi phải từ 5 đến 1000 ký tự.");
            }

            int schoolId = student.SchoolId.Value;

            var attempt = await _db.ExamAttempts
                .Include(a => a.Exam)
                .FirstOrDefaultAsync(a => a.Id == input.AttemptId && a.StudentId == student.UserId);

            if (attempt == null || attempt.Exam == null || attempt.Exam.SchoolId != schoolId)
            {
                return model_Result<int>.Fail("Không tìm thấy lượt thi hợp lệ thuộc tài khoản của em.");
            }

            bool questionInAttempt = await _db.ExamAttemptAnswers
                .AnyAsync(ans => ans.AttemptId == attempt.Id && ans.QuestionId == input.QuestionId);

            if (!questionInAttempt)
            {
                return model_Result<int>.Fail("Câu hỏi này không thuộc lượt làm bài hiện tại.");
            }

            bool hasPendingReport = await _db.QuestionIssueReports.AnyAsync(r =>
                r.ReporterStudentId == student.UserId
                && r.QuestionId == input.QuestionId
                && (r.Status == QuestionIssueStatus.Open || r.Status == QuestionIssueStatus.InReview));

            if (hasPendingReport)
            {
                return model_Result<int>.Fail("Em đã gửi phản ánh cho câu hỏi này và đang chờ giáo viên xem xét.");
            }

            var report = new QuestionIssueReport
            {
                QuestionId = input.QuestionId,
                ExamId = attempt.ExamId,
                AttemptId = attempt.Id,
                SchoolId = schoolId,
                ReporterStudentId = student.UserId,
                IssueType = input.IssueType,
                Description = description,
                Status = QuestionIssueStatus.Open,
                ReportedDuringExam = attempt.Status == ExamAttemptStatus.Doing,
                CreatedAtUtc = DateTime.UtcNow
            };

            _db.QuestionIssueReports.Add(report);
            await _db.SaveChangesAsync();

            return model_Result<int>.Success(
                report.Id,
                "Đã gửi phản ánh lỗi câu hỏi cho giáo viên xem xét. Cảm ơn em!");
        }

        public async Task<model_Result<QuestionIssueReportListViewModel>> GetReportsForTeacherAsync(
            UserSessionModel currentUser,
            QuestionIssueStatus? statusFilter = null)
        {
            if (currentUser == null || (!currentUser.IsTeacher && !currentUser.IsAdmin))
            {
                return model_Result<QuestionIssueReportListViewModel>.Fail("Bạn không có quyền xem danh sách báo lỗi câu hỏi.");
            }

            bool isSystemAdmin = AccessScopeService.IsSystemAdmin(currentUser);
            if (!isSystemAdmin && !currentUser.SchoolId.HasValue)
            {
                return model_Result<QuestionIssueReportListViewModel>.Fail("Tài khoản chưa được gắn với trường học.");
            }

            IQueryable<QuestionIssueReport> scopedQuery = ApplyTeacherScopeQuery(
                _db.QuestionIssueReports.AsNoTracking(),
                currentUser,
                _accessScope);
            if (currentUser.IsTeacher)
            {
                var attempts = ReviewableAttempts(currentUser);
                scopedQuery = scopedQuery.Where(r => r.AttemptId.HasValue && attempts.Any(a => a.Id == r.AttemptId.Value));
            }

            var statusCounts = await scopedQuery
                .GroupBy(r => r.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() })
                .ToListAsync();

            IQueryable<QuestionIssueReport> filteredQuery = statusFilter.HasValue
                ? scopedQuery.Where(r => r.Status == statusFilter.Value)
                : scopedQuery;

            var pageReports = await filteredQuery
                .Include(r => r.Question)
                .Include(r => r.Question.Subject)
                .Include(r => r.Exam)
                .Include(r => r.Attempt)
                .Include(r => r.Attempt.SchoolClass)
                .Include(r => r.ReporterStudent)
                .Include(r => r.ReporterStudent.SchoolClass)
                .Include(r => r.ResolvedByTeacher)
                .OrderByDescending(r => r.Status == QuestionIssueStatus.Open)
                .ThenByDescending(r => r.Status == QuestionIssueStatus.InReview)
                .ThenByDescending(r => r.ReportedDuringExam && r.Status == QuestionIssueStatus.Open)
                .ThenByDescending(r => r.CreatedAtUtc)
                .Take(300)
                .ToListAsync();

            var pinned = await LoadPinnedReportAnswersAsync(pageReports);
            var countMap = statusCounts.ToDictionary(x => x.Status, x => x.Count);
            var result = new QuestionIssueReportListViewModel
            {
                OpenCount = countMap.TryGetValue(QuestionIssueStatus.Open, out int openCount) ? openCount : 0,
                InReviewCount = countMap.TryGetValue(QuestionIssueStatus.InReview, out int inReviewCount) ? inReviewCount : 0,
                ResolvedCount = countMap.TryGetValue(QuestionIssueStatus.Resolved, out int resolvedCount) ? resolvedCount : 0,
                DismissedCount = countMap.TryGetValue(QuestionIssueStatus.Dismissed, out int dismissedCount) ? dismissedCount : 0,
                Items = pageReports.Select(r => MapReportItem(r, null, PinnedAnswerFor(r, pinned))).ToList()
            };
            return model_Result<QuestionIssueReportListViewModel>.Success(result);
        }

        internal static IQueryable<QuestionIssueReport> ApplyTeacherScopeQuery(
            IQueryable<QuestionIssueReport> query,
            UserSessionModel currentUser,
            IAccessScopeService accessScope)
        {
            if (currentUser == null)
            {
                return query.Where(r => false);
            }

            if (AccessScopeService.IsSystemAdmin(currentUser))
            {
                return query;
            }

            if (!currentUser.SchoolId.HasValue)
            {
                return query.Where(r => false);
            }

            int schoolId = currentUser.SchoolId.Value;
            query = query.Where(r => r.SchoolId == schoolId);

            if (currentUser.IsAdmin)
            {
                return query;
            }

            if (!currentUser.IsTeacher || accessScope == null)
            {
                return query.Where(r => false);
            }

            var subjectIds = accessScope.GetTeachingSubjectIds(currentUser);
            return query.Where(r => r.Question != null && subjectIds.Contains(r.Question.SubjectId));
        }

        public async Task<model_Result<QuestionIssueReportItemViewModel>> UpdateReportStatusAsync(
            UpdateQuestionIssueStatusInputModel input,
            UserSessionModel currentUser)
        {
            if (currentUser == null || (!currentUser.IsTeacher && !currentUser.IsAdmin))
            {
                return model_Result<QuestionIssueReportItemViewModel>.Fail("Bạn không có quyền xử lý báo lỗi câu hỏi.");
            }

            if (input == null || input.ReportId <= 0 || !Enum.IsDefined(typeof(QuestionIssueStatus), input.Status))
            {
                return model_Result<QuestionIssueReportItemViewModel>.Fail("Thông tin cập nhật trạng thái không hợp lệ.");
            }

            string teacherNote = string.IsNullOrWhiteSpace(input.TeacherNote)
                ? null
                : input.TeacherNote.Trim();
            if (teacherNote != null && teacherNote.Length > 1000)
            {
                return model_Result<QuestionIssueReportItemViewModel>.Fail("Ghi chú xử lý không được vượt quá 1000 ký tự.");
            }

            var report = await _db.QuestionIssueReports
                .Include(r => r.Question)
                .Include(r => r.Question.Subject)
                .Include(r => r.Exam)
                .Include(r => r.Attempt)
                .Include(r => r.Attempt.SchoolClass)
                .Include(r => r.ReporterStudent)
                .Include(r => r.ReporterStudent.SchoolClass)
                .Include(r => r.ResolvedByTeacher)
                .FirstOrDefaultAsync(r => r.Id == input.ReportId);

            if (report == null)
            {
                return model_Result<QuestionIssueReportItemViewModel>.Fail("Không tìm thấy báo lỗi câu hỏi.");
            }

            if (!CanTeacherManageReport(currentUser, report.SchoolId, report.Question != null ? report.Question.SubjectId : 0, _accessScope) ||
                (currentUser.IsTeacher && (!report.AttemptId.HasValue ||
                    !await ReviewableAttempts(currentUser).AnyAsync(a => a.Id == report.AttemptId.Value))))
            {
                return model_Result<QuestionIssueReportItemViewModel>.Fail("Bạn không có quyền xử lý báo lỗi thuộc trường hoặc môn học khác.");
            }

            ApplyStatusTransition(report, input.Status, teacherNote, currentUser.UserId, DateTime.UtcNow);
            await _db.SaveChangesAsync();

            string fallbackResolverName = report.ResolvedByTeacherId == currentUser.UserId
                ? currentUser.FullName
                : null;
            var pinnedAnswers = await LoadPinnedReportAnswersAsync(new[] { report });
            var item = MapReportItem(report, fallbackResolverName, PinnedAnswerFor(report, pinnedAnswers));
            return model_Result<QuestionIssueReportItemViewModel>.Success(item, "Đã cập nhật trạng thái xử lý báo lỗi.");
        }

        private IQueryable<ExamAttempt> ReviewableAttempts(UserSessionModel teacher)
        {
            var assignments = AccessScopeService.TeachingAssignments(_db.TeacherClassAssignments.AsNoTracking(),
                teacher, _accessScope.GetEffectiveTeacherSubjectId(teacher), includeArchivedClasses: true);
            return ExamWorkflowService.TeacherReviewableAttempts(_db.ExamAttempts.AsNoTracking(),
                _db.StudentClassHistories, teacher.SchoolId.Value, assignments);
        }

        internal static bool CanTeacherManageReport(
            UserSessionModel currentUser,
            int reportSchoolId,
            int questionSubjectId,
            IAccessScopeService accessScope)
        {
            if (currentUser == null) return false;
            if (AccessScopeService.IsSystemAdmin(currentUser)) return true;

            if (!currentUser.SchoolId.HasValue || currentUser.SchoolId.Value != reportSchoolId)
                return false;

            if (currentUser.IsAdmin) return true;
            if (!currentUser.IsTeacher) return false;

            return accessScope != null
                && questionSubjectId > 0
                && accessScope.CanAccessTeachingMaterial(currentUser, reportSchoolId, questionSubjectId);
        }

        internal static void ApplyStatusTransition(
            QuestionIssueReport report,
            QuestionIssueStatus newStatus,
            string teacherNote,
            int teacherUserId,
            DateTime nowUtc)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));

            bool isTerminal = newStatus == QuestionIssueStatus.Resolved || newStatus == QuestionIssueStatus.Dismissed;
            bool isNoteOnlyEditOnClosed = isTerminal && report.Status == newStatus && report.ResolvedAtUtc.HasValue;

            report.Status = newStatus;
            report.TeacherNote = teacherNote;

            if (isTerminal)
            {
                if (!isNoteOnlyEditOnClosed)
                {
                    report.ResolvedByTeacherId = teacherUserId;
                    report.ResolvedAtUtc = nowUtc;
                }
            }
            else
            {
                report.ResolvedByTeacherId = teacherUserId;
                report.ResolvedAtUtc = null;
            }
        }

        internal static QuestionIssueReportListViewModel BuildReportListViewModel(
            IList<QuestionIssueReport> scopedReports,
            QuestionIssueStatus? statusFilter)
        {
            var list = scopedReports ?? new List<QuestionIssueReport>();

            var filtered = statusFilter.HasValue
                ? list.Where(r => r.Status == statusFilter.Value)
                : list;

            var ordered = filtered
                .OrderByDescending(r => r.Status == QuestionIssueStatus.Open)
                .ThenByDescending(r => r.ReportedDuringExam && r.Status == QuestionIssueStatus.Open)
                .ThenByDescending(r => r.CreatedAtUtc)
                .Select(r => MapReportItem(r, null))
                .ToList();

            return new QuestionIssueReportListViewModel
            {
                OpenCount = list.Count(r => r.Status == QuestionIssueStatus.Open),
                InReviewCount = list.Count(r => r.Status == QuestionIssueStatus.InReview),
                ResolvedCount = list.Count(r => r.Status == QuestionIssueStatus.Resolved),
                DismissedCount = list.Count(r => r.Status == QuestionIssueStatus.Dismissed),
                Items = ordered
            };
        }

        /// <summary>
        /// Phiên bản câu hỏi học sinh thấy trong lượt thi (đã chốt lúc bắt đầu), để giáo viên xem đúng nội dung bị báo lỗi.
        /// </summary>
        private async Task<List<ExamAttemptAnswer>> LoadPinnedReportAnswersAsync(IEnumerable<QuestionIssueReport> reports)
        {
            var attemptIds = reports.Where(r => r.AttemptId.HasValue).Select(r => r.AttemptId.Value).Distinct().ToList();
            if (attemptIds.Count == 0)
                return new List<ExamAttemptAnswer>();

            var rows = await _db.ExamAttemptAnswers.AsNoTracking()
                .Where(a => attemptIds.Contains(a.AttemptId) && a.QuestionTypeAtStart != null)
                .Select(a => new { a.AttemptId, a.QuestionId, a.QuestionTypeAtStart, a.ContentHtmlAtStart })
                .ToListAsync();
            return rows.Select(a => new ExamAttemptAnswer
            {
                AttemptId = a.AttemptId,
                QuestionId = a.QuestionId,
                QuestionTypeAtStart = a.QuestionTypeAtStart,
                ContentHtmlAtStart = a.ContentHtmlAtStart
            }).ToList();
        }

        private static ExamAttemptAnswer PinnedAnswerFor(QuestionIssueReport r, IEnumerable<ExamAttemptAnswer> pinned)
        {
            return r.AttemptId.HasValue
                ? pinned.FirstOrDefault(a => a.AttemptId == r.AttemptId.Value && a.QuestionId == r.QuestionId)
                : null;
        }

        internal static QuestionIssueReportItemViewModel MapReportItem(
            QuestionIssueReport r,
            string fallbackResolverName,
            ExamAttemptAnswer pinnedAnswer = null)
        {
            bool usePinned = ExamWorkflowService.HasPinnedQuestion(pinnedAnswer);

            string reporterClassName = string.Empty;
            if (r.Attempt?.SchoolClass != null && r.Attempt.SchoolClass.SchoolId == r.SchoolId)
            {
                reporterClassName = r.Attempt.SchoolClass.ClassName ?? string.Empty;
            }
            else if (r.ReporterStudent?.SchoolClass != null && r.ReporterStudent.SchoolClass.SchoolId == r.SchoolId)
            {
                reporterClassName = r.ReporterStudent.SchoolClass.ClassName ?? string.Empty;
            }

            return new QuestionIssueReportItemViewModel
            {
                Id = r.Id,
                QuestionId = r.QuestionId,
                QuestionType = usePinned ? pinnedAnswer.QuestionTypeAtStart.Value
                    : r.Question != null ? r.Question.QuestionType : QuestionType.SingleChoice,
                QuestionSnippet = BuildPlainSnippet(usePinned ? pinnedAnswer.ContentHtmlAtStart
                    : r.Question != null ? r.Question.ContentHtml : string.Empty, 160),
                SubjectId = r.Question != null ? r.Question.SubjectId : 0,
                SubjectName = r.Question?.Subject?.SubjectName ?? string.Empty,
                ExamId = r.ExamId,
                ExamTitle = r.Exam?.Title ?? "(Không rõ đề)",
                ReporterStudentName = r.ReporterStudent?.FullName ?? "(Học sinh)",
                ReporterClassName = reporterClassName,
                IssueType = r.IssueType,
                IssueTypeLabel = GetIssueTypeLabel(r.IssueType),
                Description = r.Description,
                Status = r.Status,
                StatusLabel = GetStatusLabel(r.Status),
                ReportedDuringExam = r.ReportedDuringExam,
                TeacherNote = r.TeacherNote,
                ResolvedByTeacherName = r.ResolvedByTeacher?.FullName ?? fallbackResolverName,
                CreatedAtUtc = r.CreatedAtUtc,
                ResolvedAtUtc = r.ResolvedAtUtc
            };
        }

        internal static string BuildPlainSnippet(string html, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(html)) return string.Empty;
            string text = Regex.Replace(html, "<.*?>", " ");
            text = WebUtility.HtmlDecode(text);
            text = Regex.Replace(text, "\\s+", " ").Trim();
            if (text.Length <= maxLength) return text;
            return text.Substring(0, maxLength - 1).TrimEnd() + "…";
        }

        private static string GetIssueTypeLabel(QuestionIssueType type)
        {
            switch (type)
            {
                case QuestionIssueType.WrongAnswerKey: return "Đáp án chưa chính xác";
                case QuestionIssueType.TypoOrUnclear: return "Lỗi chính tả / Đề chưa rõ";
                case QuestionIssueType.BrokenMediaOrFormat: return "Lỗi hình ảnh / Định dạng";
                default: return "Lỗi khác";
            }
        }

        private static string GetStatusLabel(QuestionIssueStatus status)
        {
            switch (status)
            {
                case QuestionIssueStatus.Open: return "Chờ xem xét";
                case QuestionIssueStatus.InReview: return "Đang kiểm tra";
                case QuestionIssueStatus.Resolved: return "Đã chỉnh sửa";
                case QuestionIssueStatus.Dismissed: return "Không lỗi / Từ chối";
                default: return status.ToString();
            }
        }
    }
}
