using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Admin;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Practices;

namespace itexam_v2.Services.Admin
{
    public interface ISchoolYearRolloverService
    {
        Task<model_Result<RolloverRosterResponse>> GetClassRosterForRolloverAsync(
            int sourceClassId,
            string targetSchoolYear,
            UserSessionModel currentUser);

        Task<model_Result<byte[]>> BuildTemplateAsync(
            int? schoolId,
            int? sourceClassId,
            string targetSchoolYear,
            UserSessionModel currentUser);

        Task<model_Result<RolloverPreviewResultViewModel>> PreviewBatchAsync(
            RolloverBatchRequest request,
            UserSessionModel currentUser);

        Task<model_Result<RolloverPreviewResultViewModel>> PreviewExcelAsync(
            int? schoolId,
            int? sourceClassId,
            string targetSchoolYear,
            Stream fileStream,
            UserSessionModel currentUser);

        Task<model_Result<RolloverPreviewResultViewModel>> ExecuteBatchAsync(
            RolloverBatchRequest request,
            UserSessionModel currentUser);

        Task<model_Result<RolloverPreviewResultViewModel>> ExecuteExcelAsync(
            int? schoolId,
            int? sourceClassId,
            string targetSchoolYear,
            bool closeSourceClassIfEmpty,
            Stream fileStream,
            UserSessionModel currentUser);

        Task<model_Result<List<StudentClassHistoryItemViewModel>>> GetClassHistoriesAsync(
            int? schoolId,
            int? classId,
            string schoolYear,
            int? studentId,
            UserSessionModel currentUser);
    }

    public class SchoolYearRolloverService : ISchoolYearRolloverService
    {
        private readonly ItExamDbContext _db;
        private readonly IPracticeGradingGrantService _gradingGrants;

        public SchoolYearRolloverService(ItExamDbContext db, IPracticeGradingGrantService gradingGrants = null)
        {
            _db = db;
            _gradingGrants = gradingGrants ?? new PracticeGradingGrantService(_db);
        }

        private async Task<(School school, string error)> ResolveTargetSchoolAsync(
            int? requestedSchoolId,
            UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return (null, "Chỉ Quản trị viên mới có quyền thực hiện chuyển lớp / kết thúc năm học.");
            }

            int? effectiveSchoolId = AccessScopeService.GetSchoolAdminId(currentUser) ?? requestedSchoolId;
            if (!effectiveSchoolId.HasValue || effectiveSchoolId.Value <= 0)
            {
                return (null, "Vui lòng chọn Trường học cần thực hiện chuyển lớp.");
            }

            if (AccessScopeService.GetSchoolAdminId(currentUser).HasValue &&
                requestedSchoolId.HasValue &&
                requestedSchoolId.Value != effectiveSchoolId.Value)
            {
                return (null, "Bạn không có quyền thao tác trên dữ liệu của trường học khác.");
            }

            var school = await _db.Schools.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == effectiveSchoolId.Value);
            if (school == null)
            {
                return (null, "Không tìm thấy Trường học được chọn.");
            }

            return (school, null);
        }

        public async Task<model_Result<RolloverRosterResponse>> GetClassRosterForRolloverAsync(
            int sourceClassId,
            string targetSchoolYear,
            UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return model_Result<RolloverRosterResponse>.Fail("Chỉ Quản trị viên mới có quyền truy cập chức năng này.");
            }

            if (sourceClassId <= 0)
            {
                return model_Result<RolloverRosterResponse>.Fail("Vui lòng chọn Lớp nguồn cần chuyển.");
            }

            var sourceClass = await _db.Classes.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == sourceClassId);
            if (sourceClass == null)
            {
                return model_Result<RolloverRosterResponse>.Fail("Không tìm thấy lớp nguồn.");
            }

            int? adminSchoolId = AccessScopeService.GetSchoolAdminId(currentUser);
            if (adminSchoolId.HasValue && sourceClass.SchoolId != adminSchoolId.Value)
            {
                return model_Result<RolloverRosterResponse>.Fail("Bạn không có quyền thao tác trên lớp của trường học khác.");
            }

            string resolvedTargetYear = !string.IsNullOrWhiteSpace(targetSchoolYear)
                ? targetSchoolYear.Trim()
                : SchoolYearRollover.SuggestNextSchoolYear(sourceClass.SchoolYear);

            var targetClasses = await _db.Classes.AsNoTracking()
                .Where(c => c.SchoolId == sourceClass.SchoolId && c.IsActive && c.Id != sourceClass.Id)
                .OrderByDescending(c => c.SchoolYear)
                .ThenBy(c => c.Grade)
                .ThenBy(c => c.ClassName)
                .Select(c => new RolloverClassOption
                {
                    Id = c.Id,
                    ClassName = c.ClassName,
                    Grade = c.Grade,
                    SchoolYear = c.SchoolYear,
                    IsActive = c.IsActive,
                    StudentCount = c.Students.Count(u => u.Role == UserRole.Student && u.IsActive)
                })
                .ToListAsync();

            var preferredTargets = targetClasses
                .Where(c => string.Equals(c.SchoolYear, resolvedTargetYear, StringComparison.OrdinalIgnoreCase))
                .Select(c => new RolloverClassSnapshot
                {
                    ClassId = c.Id,
                    SchoolId = sourceClass.SchoolId,
                    ClassName = c.ClassName,
                    Grade = c.Grade,
                    SchoolYear = c.SchoolYear,
                    IsActive = c.IsActive
                })
                .ToList();

            var sourceSnap = new RolloverClassSnapshot
            {
                ClassId = sourceClass.Id,
                SchoolId = sourceClass.SchoolId,
                ClassName = sourceClass.ClassName,
                Grade = sourceClass.Grade,
                SchoolYear = sourceClass.SchoolYear,
                IsActive = sourceClass.IsActive
            };

            int? suggestedTargetId = SchoolYearRollover.SuggestTargetClassId(sourceSnap, preferredTargets);
            ClassRolloverAction defaultAction = sourceClass.Grade == GradeLevel.Grade9
                ? ClassRolloverAction.Graduate
                : ClassRolloverAction.Promote;

            var students = await _db.Users.AsNoTracking()
                .Where(u => u.Role == UserRole.Student &&
                            u.SchoolId == sourceClass.SchoolId &&
                            u.ClassId == sourceClass.Id)
                .OrderBy(u => u.FullName)
                .ThenBy(u => u.Username)
                .Select(u => new
                {
                    u.Id,
                    u.Username,
                    u.FullName,
                    u.IsActive
                })
                .ToListAsync();

            var response = new RolloverRosterResponse
            {
                SourceClass = new RolloverClassOption
                {
                    Id = sourceClass.Id,
                    ClassName = sourceClass.ClassName,
                    Grade = sourceClass.Grade,
                    SchoolYear = sourceClass.SchoolYear,
                    IsActive = sourceClass.IsActive,
                    StudentCount = students.Count
                },
                SuggestedTargetSchoolYear = resolvedTargetYear,
                TargetClasses = targetClasses,
                Students = students.Select(s => new RolloverSourceStudentItem
                {
                    StudentId = s.Id,
                    Username = s.Username,
                    FullName = s.FullName,
                    SourceClassId = sourceClass.Id,
                    SourceClassName = sourceClass.ClassName,
                    SourceGrade = sourceClass.Grade,
                    SourceSchoolYear = sourceClass.SchoolYear,
                    IsActive = s.IsActive,
                    SuggestedAction = defaultAction,
                    SuggestedTargetClassId = defaultAction == ClassRolloverAction.Promote ? suggestedTargetId : null
                }).ToList()
            };

            return model_Result<RolloverRosterResponse>.Success(response);
        }

        public async Task<model_Result<byte[]>> BuildTemplateAsync(
            int? schoolId,
            int? sourceClassId,
            string targetSchoolYear,
            UserSessionModel currentUser)
        {
            var (school, err) = await ResolveTargetSchoolAsync(schoolId, currentUser);
            if (err != null) return model_Result<byte[]>.Fail(err);

            List<RolloverSourceStudentItem> students = new List<RolloverSourceStudentItem>();
            List<RolloverClassOption> targetClasses;
            string effectiveTargetYear = targetSchoolYear;

            if (sourceClassId.HasValue && sourceClassId.Value > 0)
            {
                var roster = await GetClassRosterForRolloverAsync(sourceClassId.Value, targetSchoolYear, currentUser);
                if (!roster.IsSuccess) return model_Result<byte[]>.Fail(roster.Message);
                students = roster.Data.Students;
                targetClasses = roster.Data.TargetClasses;
                effectiveTargetYear = roster.Data.SuggestedTargetSchoolYear;
            }
            else
            {
                targetClasses = await _db.Classes.AsNoTracking()
                    .Where(c => c.SchoolId == school.Id && c.IsActive)
                    .OrderByDescending(c => c.SchoolYear)
                    .ThenBy(c => c.Grade)
                    .ThenBy(c => c.ClassName)
                    .Select(c => new RolloverClassOption
                    {
                        Id = c.Id,
                        ClassName = c.ClassName,
                        Grade = c.Grade,
                        SchoolYear = c.SchoolYear,
                        IsActive = c.IsActive
                    })
                    .ToListAsync();
            }

            byte[] bytes = SchoolYearRollover.BuildTemplateWorkbook(
                school.SchoolName,
                effectiveTargetYear,
                students,
                targetClasses);
            return model_Result<byte[]>.Success(bytes);
        }

        public async Task<model_Result<RolloverPreviewResultViewModel>> PreviewBatchAsync(
            RolloverBatchRequest request,
            UserSessionModel currentUser)
        {
            if (request == null || request.Items == null || request.Items.Count == 0)
            {
                return model_Result<RolloverPreviewResultViewModel>.Fail("Chưa có học sinh nào trong danh sách chuyển lớp.");
            }

            var (school, err) = await ResolveTargetSchoolAsync(request.SchoolId, currentUser);
            if (err != null) return model_Result<RolloverPreviewResultViewModel>.Fail(err);

            var preview = await BuildSchoolPreviewAsync(
                school,
                request.SourceClassId,
                request.TargetSchoolYear,
                request.Items);

            return model_Result<RolloverPreviewResultViewModel>.Success(preview);
        }

        public async Task<model_Result<RolloverPreviewResultViewModel>> PreviewExcelAsync(
            int? schoolId,
            int? sourceClassId,
            string targetSchoolYear,
            Stream fileStream,
            UserSessionModel currentUser)
        {
            var (school, err) = await ResolveTargetSchoolAsync(schoolId, currentUser);
            if (err != null) return model_Result<RolloverPreviewResultViewModel>.Fail(err);

            var items = SchoolYearRollover.ParseExcelStream(fileStream, targetSchoolYear, out string fatalError);
            if (!string.IsNullOrWhiteSpace(fatalError))
            {
                return model_Result<RolloverPreviewResultViewModel>.Fail(fatalError);
            }

            var preview = await BuildSchoolPreviewAsync(school, sourceClassId, targetSchoolYear, items);
            return model_Result<RolloverPreviewResultViewModel>.Success(preview);
        }

        public async Task<model_Result<RolloverPreviewResultViewModel>> ExecuteExcelAsync(
            int? schoolId,
            int? sourceClassId,
            string targetSchoolYear,
            bool closeSourceClassIfEmpty,
            Stream fileStream,
            UserSessionModel currentUser)
        {
            var (school, err) = await ResolveTargetSchoolAsync(schoolId, currentUser);
            if (err != null) return model_Result<RolloverPreviewResultViewModel>.Fail(err);

            var items = SchoolYearRollover.ParseExcelStream(fileStream, targetSchoolYear, out string fatalError);
            if (!string.IsNullOrWhiteSpace(fatalError))
            {
                return model_Result<RolloverPreviewResultViewModel>.Fail(fatalError);
            }

            return await ExecuteBatchInternalAsync(
                school,
                sourceClassId,
                targetSchoolYear,
                closeSourceClassIfEmpty,
                items,
                currentUser);
        }

        public async Task<model_Result<RolloverPreviewResultViewModel>> ExecuteBatchAsync(
            RolloverBatchRequest request,
            UserSessionModel currentUser)
        {
            if (request == null || request.Items == null || request.Items.Count == 0)
            {
                return model_Result<RolloverPreviewResultViewModel>.Fail("Chưa có học sinh nào trong danh sách chuyển lớp.");
            }

            var (school, err) = await ResolveTargetSchoolAsync(request.SchoolId, currentUser);
            if (err != null) return model_Result<RolloverPreviewResultViewModel>.Fail(err);

            return await ExecuteBatchInternalAsync(
                school,
                request.SourceClassId,
                request.TargetSchoolYear,
                request.CloseSourceClassIfEmpty,
                request.Items,
                currentUser);
        }

        private async Task<RolloverPreviewResultViewModel> BuildSchoolPreviewAsync(
            School school,
            int? sourceClassId,
            string targetSchoolYear,
            IReadOnlyList<RolloverItemInputModel> items)
        {
            var schoolClasses = await _db.Classes.AsNoTracking()
                .Where(c => c.SchoolId == school.Id)
                .Select(c => new RolloverClassSnapshot
                {
                    ClassId = c.Id,
                    SchoolId = c.SchoolId,
                    ClassName = c.ClassName,
                    Grade = c.Grade,
                    SchoolYear = c.SchoolYear,
                    IsActive = c.IsActive
                })
                .ToListAsync();

            var classMap = schoolClasses.ToDictionary(c => c.ClassId);

            var rawStudents = await _db.Users.AsNoTracking()
                .Where(u => u.Role == UserRole.Student && u.SchoolId == school.Id)
                .Select(u => new
                {
                    u.Id,
                    u.Username,
                    u.FullName,
                    u.SchoolId,
                    u.ClassId,
                    u.IsActive
                })
                .ToListAsync();

            var studentSnapshots = rawStudents.Select(u =>
            {
                RolloverClassSnapshot cls = null;
                if (u.ClassId.HasValue) classMap.TryGetValue(u.ClassId.Value, out cls);
                return new RolloverStudentSnapshot
                {
                    StudentId = u.Id,
                    Username = u.Username,
                    FullName = u.FullName,
                    SchoolId = u.SchoolId,
                    ClassId = u.ClassId,
                    ClassName = cls?.ClassName,
                    Grade = cls?.Grade,
                    SchoolYear = cls?.SchoolYear,
                    IsActive = u.IsActive
                };
            }).ToList();

            return SchoolYearRollover.BuildPreview(
                school.SchoolName,
                school.Id,
                sourceClassId,
                targetSchoolYear,
                items,
                studentSnapshots,
                schoolClasses);
        }

        private async Task<model_Result<RolloverPreviewResultViewModel>> ExecuteBatchInternalAsync(
            School school,
            int? sourceClassId,
            string targetSchoolYear,
            bool closeSourceClassIfEmpty,
            IReadOnlyList<RolloverItemInputModel> items,
            UserSessionModel currentUser)
        {
            var preview = await BuildSchoolPreviewAsync(school, sourceClassId, targetSchoolYear, items);
            if (preview.ErrorRows > 0)
            {
                return model_Result<RolloverPreviewResultViewModel>.Fail(
                    $"Danh sách còn {preview.ErrorRows} dòng lỗi. Vui lòng kiểm tra và sửa hết lỗi trước khi xác nhận chuyển lớp.");
            }

            var validRows = preview.Rows.Where(r => r.Status == "valid" && r.StudentId.HasValue).ToList();
            if (validRows.Count == 0)
            {
                return model_Result<RolloverPreviewResultViewModel>.Fail("Không có học sinh nào thay đổi lớp hoặc tốt nghiệp để thực hiện.");
            }

            string batchId = Guid.NewGuid().ToString("N");
            DateTime now = DateTime.Now;

            using (var tx = _db.Database.BeginTransaction())
            {
                try
                {
                    var studentIds = validRows.Select(r => r.StudentId.Value).Distinct().ToList();
                    var students = await _db.Users
                        .Where(u => studentIds.Contains(u.Id) && u.Role == UserRole.Student && u.SchoolId == school.Id)
                        .ToDictionaryAsync(u => u.Id);

                    var allClassIds = validRows
                        .SelectMany(r => new[] { r.SourceClassId, r.TargetClassId })
                        .Where(id => id.HasValue)
                        .Select(id => id.Value)
                        .Distinct()
                        .ToList();

                    var classesById = await _db.Classes
                        .Where(c => allClassIds.Contains(c.Id) && c.SchoolId == school.Id)
                        .ToDictionaryAsync(c => c.Id);

                    var openHistories = await _db.StudentClassHistories
                        .Where(h => studentIds.Contains(h.StudentId) && h.EffectiveTo == null)
                        .ToListAsync();
                    var openHistoriesByStudent = openHistories
                        .GroupBy(h => h.StudentId)
                        .ToDictionary(g => g.Key, g => g.ToList());

                    // Backfill ClassId cho các bài làm cũ chưa có ClassId trước khi đổi lớp
                    var unlinkedAttempts = await _db.ExamAttempts
                        .Where(a => studentIds.Contains(a.StudentId) && a.ClassId == null)
                        .ToListAsync();
                    var unlinkedPractices = await _db.StudentPractices
                        .Where(p => studentIds.Contains(p.StudentId) && p.ClassId == null)
                        .ToListAsync();

                    foreach (var row in validRows)
                    {
                        if (!students.TryGetValue(row.StudentId.Value, out var student))
                        {
                            tx.Rollback();
                            return model_Result<RolloverPreviewResultViewModel>.Fail(
                                $"Học sinh '{row.Username}' không còn tồn tại trong trường. Vui lòng xem trước lại.");
                        }

                        if (student.ClassId != row.SourceClassId)
                        {
                            tx.Rollback();
                            return model_Result<RolloverPreviewResultViewModel>.Fail(
                                $"Học sinh '{student.FullName}' ({student.Username}) vừa được chuyển lớp bởi một thao tác khác. Vui lòng xem trước lại trước khi xác nhận.");
                        }

                        int? oldClassId = student.ClassId;
                        SchoolClass oldClass = oldClassId.HasValue && classesById.TryGetValue(oldClassId.Value, out var oc)
                            ? oc
                            : null;

                        if (oldClassId.HasValue)
                        {
                            foreach (var att in unlinkedAttempts.Where(a => a.StudentId == student.Id && !a.ClassId.HasValue))
                            {
                                att.ClassId = oldClassId.Value;
                            }
                            foreach (var pr in unlinkedPractices.Where(p => p.StudentId == student.Id && !p.ClassId.HasValue))
                            {
                                pr.ClassId = oldClassId.Value;
                            }
                        }

                        var closingStatus = SchoolYearRollover.MapClosingStatus(row.Action);

                        // Đóng bản ghi lịch sử đang mở (hoặc tạo bản ghi lịch sử lớp cũ nếu dữ liệu trước đây chưa có)
                        if (openHistoriesByStudent.TryGetValue(student.Id, out var activeHistories) && activeHistories.Count > 0)
                        {
                            foreach (var h in activeHistories)
                            {
                                h.EffectiveTo = now;
                                h.Status = closingStatus;
                                h.RolloverBatchId = batchId;
                                if (!string.IsNullOrWhiteSpace(row.Note))
                                {
                                    h.Note = row.Note;
                                }
                            }
                        }
                        else if (oldClass != null)
                        {
                            _db.StudentClassHistories.Add(new StudentClassHistory
                            {
                                StudentId = student.Id,
                                ClassId = oldClass.Id,
                                SchoolId = oldClass.SchoolId,
                                SchoolYear = oldClass.SchoolYear,
                                Grade = oldClass.Grade,
                                EffectiveFrom = student.CreatedAt,
                                EffectiveTo = now,
                                Status = closingStatus,
                                RolloverBatchId = batchId,
                                Note = row.Note,
                                CreatedByUserId = currentUser.UserId,
                                CreatedAt = now
                            });
                        }

                        if (row.Action == ClassRolloverAction.Graduate)
                        {
                            // Học sinh tốt nghiệp: gỡ khỏi lớp và khóa tài khoản đăng nhập vĩnh viễn
                            student.ClassId = null;
                            student.IsActive = false;
                            student.SecurityStamp = Guid.NewGuid().ToString("N");
                            student.UpdatedAt = now;
                        }
                        else if (row.TargetClassId.HasValue && classesById.TryGetValue(row.TargetClassId.Value, out var targetClass))
                        {
                            student.ClassId = targetClass.Id;
                            student.SecurityStamp = Guid.NewGuid().ToString("N");
                            student.UpdatedAt = now;

                            _db.StudentClassHistories.Add(new StudentClassHistory
                            {
                                StudentId = student.Id,
                                ClassId = targetClass.Id,
                                SchoolId = targetClass.SchoolId,
                                SchoolYear = targetClass.SchoolYear,
                                Grade = targetClass.Grade,
                                EffectiveFrom = now,
                                EffectiveTo = null,
                                Status = StudentClassHistoryStatus.Active,
                                RolloverBatchId = batchId,
                                Note = row.Note,
                                CreatedByUserId = currentUser.UserId,
                                CreatedAt = now
                            });
                        }

                        row.Status = "applied";
                    }

                    await _db.SaveChangesAsync();

                    if (closeSourceClassIfEmpty && sourceClassId.HasValue && sourceClassId.Value > 0)
                    {
                        var srcCls = await _db.Classes
                            .FirstOrDefaultAsync(c => c.Id == sourceClassId.Value && c.SchoolId == school.Id);
                        if (srcCls != null && srcCls.IsActive)
                        {
                            bool hasRemaining = await _db.Users
                                .AnyAsync(u => u.Role == UserRole.Student && u.ClassId == srcCls.Id);
                            if (!hasRemaining)
                            {
                                srcCls.IsActive = false;
                                await _db.SaveChangesAsync();
                                preview.SourceClassClosed = true;
                            }
                        }
                    }

                    tx.Commit();

                    await _gradingGrants.RevokeForStudentsAsync(
                        validRows.Where(r => r.StudentId.HasValue).Select(r => r.StudentId.Value),
                        "school_year_rollover");

                    preview.BatchId = batchId;
                    preview.AppliedRows = validRows.Count;
                    string closeSuffix = preview.SourceClassClosed ? " Đã tự động đóng lớp nguồn." : string.Empty;
                    return model_Result<RolloverPreviewResultViewModel>.Success(
                        preview,
                        $"Đã chuyển lớp / cập nhật thành công {validRows.Count} học sinh.{closeSuffix}");
                }
                catch (Exception ex)
                {
                    tx.Rollback();
                    return model_Result<RolloverPreviewResultViewModel>.Fail(SafeErrors.PublicMessage(ex, "SchoolYear.Rollover", "Chưa thể chuyển lớp. Vui lòng thử lại."));
                }
            }
        }

        public async Task<model_Result<List<StudentClassHistoryItemViewModel>>> GetClassHistoriesAsync(
            int? schoolId,
            int? classId,
            string schoolYear,
            int? studentId,
            UserSessionModel currentUser)
        {
            var (school, err) = await ResolveTargetSchoolAsync(schoolId, currentUser);
            if (err != null) return model_Result<List<StudentClassHistoryItemViewModel>>.Fail(err);

            var query = _db.StudentClassHistories.AsNoTracking()
                .Where(h => h.SchoolId == school.Id);

            if (classId.HasValue && classId.Value > 0)
                query = query.Where(h => h.ClassId == classId.Value);

            if (!string.IsNullOrWhiteSpace(schoolYear))
            {
                string sy = schoolYear.Trim();
                query = query.Where(h => h.SchoolYear == sy);
            }

            if (studentId.HasValue && studentId.Value > 0)
                query = query.Where(h => h.StudentId == studentId.Value);

            var rows = await query
                .OrderByDescending(h => h.EffectiveFrom)
                .ThenBy(h => h.Student.FullName)
                .Take(500)
                .Select(h => new
                {
                    h.Id,
                    h.StudentId,
                    h.SchoolId,
                    StudentSchoolId = h.Student.SchoolId,
                    Username = h.Student.Username,
                    FullName = h.Student.FullName,
                    h.ClassId,
                    ClassName = h.SchoolClass.ClassName,
                    h.Grade,
                    h.SchoolYear,
                    h.Status,
                    h.EffectiveFrom,
                    h.EffectiveTo,
                    h.Note
                })
                .ToListAsync();

            bool isSystemAdmin = AccessScopeService.IsSystemAdmin(currentUser);
            var result = rows.Select(h =>
            {
                bool sameSchool = isSystemAdmin || h.StudentSchoolId == h.SchoolId;
                return new StudentClassHistoryItemViewModel
                {
                    Id = h.Id,
                    StudentId = h.StudentId,
                    Username = sameSchool ? h.Username : $"[Đã chuyển trường #{h.StudentId}]",
                    FullName = sameSchool ? h.FullName : $"Học sinh đã chuyển trường (#{h.StudentId})",
                    ClassId = h.ClassId,
                    ClassName = h.ClassName,
                    Grade = h.Grade,
                    SchoolYear = h.SchoolYear,
                    Status = h.Status,
                    StatusLabel = SchoolYearRollover.GetHistoryStatusLabel(h.Status),
                    EffectiveFromText = h.EffectiveFrom.ToString("dd/MM/yyyy"),
                    EffectiveToText = h.EffectiveTo.HasValue ? h.EffectiveTo.Value.ToString("dd/MM/yyyy") : "Hiện tại",
                    Note = h.Note
                };
            }).ToList();

            return model_Result<List<StudentClassHistoryItemViewModel>>.Success(result);
        }

        /// <summary>
        /// Đồng bộ lịch sử lớp khi quản trị viên tạo mới hoặc sửa lớp của học sinh thủ công.
        /// </summary>
        internal static async Task SyncManualClassChangeAsync(
            ItExamDbContext db,
            AppUser student,
            int? oldClassId,
            SchoolClass newClass,
            int? actorUserId,
            DateTime now)
        {
            if (student == null || student.Role != UserRole.Student) return;
            if (oldClassId == newClass?.Id) return;

            var openHistories = await db.StudentClassHistories
                .Where(h => h.StudentId == student.Id && h.EffectiveTo == null)
                .ToListAsync();

            if (openHistories.Count > 0)
            {
                foreach (var h in openHistories)
                {
                    h.EffectiveTo = now;
                    h.Status = StudentClassHistoryStatus.Transferred;
                }
            }
            else if (oldClassId.HasValue)
            {
                var oldClass = await db.Classes.AsNoTracking().FirstOrDefaultAsync(c => c.Id == oldClassId.Value);
                if (oldClass != null)
                {
                    db.StudentClassHistories.Add(new StudentClassHistory
                    {
                        StudentId = student.Id,
                        ClassId = oldClass.Id,
                        SchoolId = oldClass.SchoolId,
                        SchoolYear = oldClass.SchoolYear,
                        Grade = oldClass.Grade,
                        EffectiveFrom = student.CreatedAt,
                        EffectiveTo = now,
                        Status = StudentClassHistoryStatus.Transferred,
                        CreatedByUserId = actorUserId,
                        CreatedAt = now
                    });
                }
            }

            if (newClass != null)
            {
                db.StudentClassHistories.Add(new StudentClassHistory
                {
                    StudentId = student.Id,
                    ClassId = newClass.Id,
                    SchoolId = newClass.SchoolId,
                    SchoolYear = newClass.SchoolYear,
                    Grade = newClass.Grade,
                    EffectiveFrom = now,
                    EffectiveTo = null,
                    Status = StudentClassHistoryStatus.Active,
                    CreatedByUserId = actorUserId,
                    CreatedAt = now
                });
            }
        }
    }
}
