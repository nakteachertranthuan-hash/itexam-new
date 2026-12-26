using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;

namespace itexam_v2.Services.Auth
{
    /// <summary>
    /// Dịch vụ tập trung kiểm tra phạm vi phân quyền (Trường - Lớp - Môn học) dùng chung cho các Service.
    /// </summary>
    public interface IAccessScopeService
    {
        /// <summary>
        /// Trả về null nếu là Admin hệ thống (không giới hạn lớp).
        /// Trả về danh sách ClassId được phân công (IsActive = true) nếu là Giáo viên.
        /// Trả về danh sách rỗng nếu không có quyền hoặc chưa được phân công lớp nào.
        /// </summary>
        Task<List<int>> GetAccessibleClassIdsAsync(UserSessionModel currentUser, bool includeArchivedClasses = false, int? subjectId = null);

        /// <summary>
        /// Kiểm tra người dùng có quyền xem/chấm bài/khóa tệp của một lớp cụ thể hay không.
        /// </summary>
        Task<bool> CanAccessClassAsync(UserSessionModel currentUser, int classId, bool includeArchivedClasses = false, int? subjectId = null);

        /// <summary>
        /// Kiểm tra người dùng có quyền xem/chấm bài của một học sinh cụ thể hay không (chống IDOR).
        /// </summary>
        Task<bool> CanAccessStudentAsync(UserSessionModel currentUser, int studentId, bool includeArchivedClasses = false, int? subjectId = null);

        /// <summary>
        /// Kiểm tra Giáo viên/Admin có quyền xem & dùng chung học liệu (Bài giảng, Thực hành, Câu hỏi, Đề thi) hay không.
        /// Quy tắc: Giáo viên dùng chung toàn bộ học liệu cùng Trường (hoặc dùng chung toàn hệ thống) và cùng Môn học.
        /// </summary>
        bool CanAccessTeachingMaterial(UserSessionModel currentUser, int? resourceSchoolId, int resourceSubjectId);

        bool CanModifyTeachingMaterial(UserSessionModel currentUser, int? resourceSchoolId, int resourceSubjectId);

        /// <summary>
        /// Kiểm tra Học sinh có quyền xem học liệu/đề kiểm tra đang mở hay không.
        /// Quy tắc: Đúng Khối và thuộc Trường của học sinh (hoặc học liệu dùng chung toàn hệ thống).
        /// </summary>
        bool CanStudentAccessMaterial(UserSessionModel currentUser, int? resourceSchoolId, GradeLevel resourceGrade, GradeLevel studentGrade);

        /// <summary>
        /// Lấy SubjectId hiệu lực của Giáo viên (mặc định trả về 1 - Tin học nếu dữ liệu cũ chưa gán).
        /// </summary>
        int GetEffectiveTeacherSubjectId(UserSessionModel currentUser);

        List<int> GetTeachingSubjectIds(UserSessionModel currentUser);
    }

    public class AccessScopeService : IAccessScopeService
    {
        private readonly ItExamDbContext _db;

        public AccessScopeService(ItExamDbContext db)
        {
            _db = db;
        }

        internal static int? GetSchoolAdminId(UserSessionModel user)
        {
            return user != null && user.IsAdmin ? user.SchoolId : null;
        }

        internal static bool CanSchoolAdminReadMaterial(UserSessionModel user, int? resourceSchoolId)
        {
            int? schoolId = GetSchoolAdminId(user);
            return !schoolId.HasValue || !resourceSchoolId.HasValue || resourceSchoolId == schoolId;
        }

        internal static bool CanSchoolAdminModifyMaterial(UserSessionModel user, int? resourceSchoolId)
        {
            int? schoolId = GetSchoolAdminId(user);
            return !schoolId.HasValue || resourceSchoolId == schoolId;
        }

        internal static IQueryable<SchoolClass> ClassesInSchool(IQueryable<SchoolClass> classes, int schoolId)
        {
            return classes.Where(c => c.SchoolId == schoolId);
        }

        internal static IQueryable<AppUser> UsersInSchool(IQueryable<AppUser> users, int schoolId)
        {
            return users.Where(u => u.SchoolId == schoolId);
        }

        internal static IQueryable<ExamAttempt> ExamAttemptsInSchool(IQueryable<ExamAttempt> attempts, int schoolId)
        {
            return attempts.Where(a => a.Student.SchoolId == schoolId &&
                                       a.Exam.SchoolId == schoolId);
        }

        internal static bool IsSystemAdmin(UserSessionModel user)
        {
            return user != null && user.IsAdmin && !user.SchoolId.HasValue;
        }

        internal static bool CanAccessExamSchool(UserSessionModel user, int? examSchoolId)
        {
            return IsSystemAdmin(user) ||
                (user != null && user.SchoolId.HasValue && user.SchoolId == examSchoolId);
        }

        internal static IQueryable<Exam> ExamsInScope(IQueryable<Exam> exams, UserSessionModel user)
        {
            if (user == null || user.IsAdmin || !user.SchoolId.HasValue) return exams.Where(e => false);
            int schoolId = user.SchoolId.Value;
            return exams.Where(e => e.SchoolId == schoolId);
        }

        internal static IQueryable<StudentPractice> StudentPracticesInSchool(IQueryable<StudentPractice> practices, int schoolId)
        {
            return practices.Where(p => p.Student.SchoolId == schoolId &&
                                        p.Topic != null && p.Topic.SchoolId == schoolId);
        }

        internal static IQueryable<StudentPractice> PracticesOwnedByStudent(IQueryable<StudentPractice> practices, int studentId)
        {
            return practices.Where(p => p.StudentId == studentId);
        }

        internal static List<StudentPractice> ReviewOnlyPractices(IEnumerable<StudentPractice> practices,
            IEnumerable<PracticeTopic> visibleTopics)
        {
            var visibleTopicIds = new HashSet<int>(visibleTopics.Select(t => t.Id));
            return practices.Where(p => !p.TopicId.HasValue || !visibleTopicIds.Remove(p.TopicId.Value)).ToList();
        }

        internal static IQueryable<PracticeTopic> PracticeTopicsForStaff(
            IQueryable<PracticeTopic> topics, UserSessionModel user, IEnumerable<int> subjectIds)
        {
            if (user == null || !user.IsTeacher || !user.SchoolId.HasValue)
            {
                return topics.Where(t => false);
            }

            return PracticeTopicsInSchool(topics, user.SchoolId).Where(t => subjectIds.Contains(t.SubjectId));
        }

        internal static IQueryable<PracticeTopic> PracticeTopicsInSchool(IQueryable<PracticeTopic> topics, int? schoolId)
        {
            return schoolId.HasValue ? topics.Where(t => t.SchoolId == schoolId) : topics.Where(t => false);
        }

        internal static IQueryable<StudentPractice> StudentPracticesForStaff(
            IQueryable<StudentPractice> practices, UserSessionModel user, IEnumerable<int> subjectIds)
        {
            if (user == null || !user.IsTeacher || !user.SchoolId.HasValue)
            {
                return practices.Where(p => false);
            }

            return StudentPracticesInSchool(practices, user.SchoolId.Value)
                .Where(p => subjectIds.Contains(p.Topic.SubjectId));
        }

        internal static Task<bool> CanAccessPracticeClassAsync(IAccessScopeService scope, UserSessionModel teacher,
            StudentPractice practice, bool includeArchivedClasses, int? subjectId = null)
        {
            return practice.ClassId.HasValue
                ? scope.CanAccessClassAsync(teacher, practice.ClassId.Value, includeArchivedClasses, subjectId)
                : scope.CanAccessStudentAsync(teacher, practice.StudentId, includeArchivedClasses, subjectId);
        }

        public async Task<List<int>> GetAccessibleClassIdsAsync(UserSessionModel currentUser, bool includeArchivedClasses = false,
            int? subjectId = null)
        {
            if (currentUser == null || !currentUser.IsTeacher)
            {
                return new List<int>();
            }

            return await SubjectClassAssignmentsForTeacher(
                    _db.TeacherClassAssignments.AsNoTracking(), currentUser, includeArchivedClasses, subjectId)
                .Select(a => a.ClassId)
                .Distinct()
                .ToListAsync();
        }

        public async Task<bool> CanAccessClassAsync(UserSessionModel currentUser, int classId, bool includeArchivedClasses = false,
            int? subjectId = null)
        {
            if (currentUser == null || !currentUser.IsTeacher || classId <= 0)
            {
                return false;
            }

            return await SubjectClassAssignmentsForTeacher(
                    _db.TeacherClassAssignments.AsNoTracking(), currentUser, includeArchivedClasses, subjectId)
                .AnyAsync(a => a.ClassId == classId);
        }

        internal async Task<List<int>> GetStudentAccountClassIdsAsync(UserSessionModel teacher)
        {
            if (teacher == null || !teacher.IsTeacher || !teacher.SchoolId.HasValue)
                return new List<int>();

            return await ClassAssignmentsForTeacher(
                    _db.TeacherClassAssignments.AsNoTracking(), teacher, includeArchivedClasses: false)
                .Select(a => a.ClassId).Distinct().ToListAsync();
        }

        internal async Task<bool> CanManageStudentAccountsInClassAsync(UserSessionModel teacher, int classId)
        {
            if (teacher == null || !teacher.IsTeacher || !teacher.SchoolId.HasValue || classId <= 0)
                return false;

            return await ClassAssignmentsForTeacher(
                    _db.TeacherClassAssignments.AsNoTracking(), teacher, includeArchivedClasses: false)
                .AnyAsync(a => a.ClassId == classId);
        }

        internal static IQueryable<TeacherClassAssignment> ClassAssignmentsInSchool(
            IQueryable<TeacherClassAssignment> assignments, int? schoolId, bool includeArchivedClasses)
        {
            return assignments.Where(a => a.IsActive &&
                (includeArchivedClasses || a.SchoolClass.IsActive) &&
                (!schoolId.HasValue || a.SchoolClass.SchoolId == schoolId));
        }

        internal static IQueryable<TeacherClassAssignment> ClassAssignmentsForTeacher(
            IQueryable<TeacherClassAssignment> assignments, UserSessionModel teacher, bool includeArchivedClasses)
        {
            if (teacher == null || !teacher.IsTeacher || !teacher.SchoolId.HasValue)
                return assignments.Where(a => false);
            return ClassAssignmentsInSchool(assignments, teacher.SchoolId, includeArchivedClasses)
                .Where(a => a.TeacherId == teacher.UserId);
        }

        internal IQueryable<TeacherClassAssignment> SubjectClassAssignmentsForTeacher(
            IQueryable<TeacherClassAssignment> assignments, UserSessionModel teacher, bool includeArchivedClasses, int? subjectId = null)
        {
            int primary = GetEffectiveTeacherSubjectId(teacher);
            int target = subjectId ?? primary;
            return TeachingAssignments(assignments, teacher, primary, includeArchivedClasses)
                .Where(a => a.SubjectId == target);
        }

        internal static IQueryable<TeacherClassAssignment> TeachingAssignments(
            IQueryable<TeacherClassAssignment> assignments, UserSessionModel teacher, int primary, bool includeArchivedClasses)
        {
            if (teacher == null || !teacher.IsTeacher)
                return assignments.Where(a => false);

            var rows = ClassAssignmentsForTeacher(assignments, teacher, includeArchivedClasses);
            if (!teacher.SchoolId.HasValue)
                return rows.Where(a => a.SubjectId == primary);

            var activeSubjects = ClassAssignmentsForTeacher(assignments, teacher, includeArchivedClasses: false)
                .Select(a => a.SubjectId);
            return rows.Where(a => a.SubjectId == primary || activeSubjects.Contains(a.SubjectId));
        }

        internal static IQueryable<TeacherClassAssignment> HistoricalTeachingAssignments(
            IQueryable<TeacherClassAssignment> assignments, UserSessionModel teacher)
        {
            if (teacher == null || !teacher.IsTeacher || !teacher.SchoolId.HasValue)
                return assignments.Where(a => false);

            return ClassAssignmentsForTeacher(assignments, teacher, includeArchivedClasses: true);
        }

        public async Task<bool> CanAccessStudentAsync(UserSessionModel currentUser, int studentId, bool includeArchivedClasses = false,
            int? subjectId = null)
        {
            if (currentUser == null || studentId <= 0)
            {
                return false;
            }

            // Học sinh chỉ được truy cập dữ liệu của chính mình
            if (currentUser.IsStudent)
            {
                return currentUser.UserId == studentId;
            }

            if (!currentUser.IsTeacher)
            {
                return false;
            }

            var studentInfo = await _db.Users
                .AsNoTracking()
                .Where(u => u.Id == studentId && u.Role == UserRole.Student)
                .Select(u => new { u.ClassId, u.SchoolId })
                .FirstOrDefaultAsync();

            if (studentInfo == null)
            {
                return false;
            }

            if (currentUser.SchoolId.HasValue && studentInfo.SchoolId != currentUser.SchoolId)
            {
                return false;
            }

            if (studentInfo.ClassId.HasValue)
            {
                return await CanAccessClassAsync(currentUser, studentInfo.ClassId.Value, includeArchivedClasses, subjectId);
            }

            if (!includeArchivedClasses)
            {
                return false;
            }

            var accessibleClassIds = await GetAccessibleClassIdsAsync(currentUser, includeArchivedClasses: true, subjectId: subjectId);
            if (accessibleClassIds.Count == 0)
            {
                return false;
            }

            return await _db.StudentClassHistories
                .AsNoTracking()
                .AnyAsync(h => h.StudentId == studentId && accessibleClassIds.Contains(h.ClassId));
        }

        public bool CanAccessTeachingMaterial(UserSessionModel currentUser, int? resourceSchoolId, int resourceSubjectId)
        {
            return CanAccessTeachingMaterial(currentUser, resourceSchoolId, resourceSubjectId,
                () => GetTeachingSubjectIds(currentUser));
        }

        internal static bool CanAccessTeachingMaterial(UserSessionModel currentUser, int? resourceSchoolId,
            int resourceSubjectId, System.Func<IEnumerable<int>> getSubjectIds)
        {
            if (currentUser == null)
            {
                return false;
            }

            if (!currentUser.IsTeacher)
            {
                return false;
            }

            bool schoolMatched = (!resourceSchoolId.HasValue)
                                 || (currentUser.SchoolId.HasValue && resourceSchoolId.Value == currentUser.SchoolId.Value);

            return schoolMatched && (resourceSubjectId == PrimarySubjectId(currentUser) ||
                getSubjectIds().Contains(resourceSubjectId));
        }

        public bool CanModifyTeachingMaterial(UserSessionModel currentUser, int? resourceSchoolId, int resourceSubjectId)
        {
            return CanModifyTeachingMaterial(currentUser, resourceSchoolId, resourceSubjectId,
                () => GetTeachingSubjectIds(currentUser));
        }

        internal static bool CanModifyTeachingMaterial(UserSessionModel currentUser, int? resourceSchoolId,
            int resourceSubjectId, System.Func<IEnumerable<int>> getSubjectIds)
        {
            return CanSchoolAdminModifyMaterial(currentUser, resourceSchoolId) &&
                CanAccessTeachingMaterial(currentUser, resourceSchoolId, resourceSubjectId, getSubjectIds);
        }

        public bool CanStudentAccessMaterial(
            UserSessionModel currentUser,
            int? resourceSchoolId,
            GradeLevel resourceGrade,
            GradeLevel studentGrade)
        {
            if (currentUser == null || !currentUser.IsStudent)
            {
                return false;
            }

            if (resourceGrade != studentGrade)
            {
                return false;
            }

            return !resourceSchoolId.HasValue
                   || (currentUser.SchoolId.HasValue && resourceSchoolId.Value == currentUser.SchoolId.Value);
        }

        public int GetEffectiveTeacherSubjectId(UserSessionModel currentUser)
        {
            return PrimarySubjectId(currentUser);
        }

        private static int PrimarySubjectId(UserSessionModel currentUser)
        {
            return (currentUser != null && currentUser.SubjectId.HasValue && currentUser.SubjectId.Value > 0)
                ? currentUser.SubjectId.Value
                : 1; // Mặc định 1 = Môn Tin học
        }

        public List<int> GetTeachingSubjectIds(UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsTeacher)
                return new List<int>();

            int primary = GetEffectiveTeacherSubjectId(currentUser);
            var assignments = _db?.TeacherClassAssignments;
            if (assignments == null || !currentUser.SchoolId.HasValue)
                return new List<int> { primary };

            return TeachingSubjectIds(assignments.AsNoTracking(), currentUser, primary).ToList();
        }

        internal static IEnumerable<int> TeachingSubjectIds(
            IQueryable<TeacherClassAssignment> assignments, UserSessionModel teacher, int primary)
        {
            return ClassAssignmentsForTeacher(assignments, teacher, includeArchivedClasses: false)
                .Select(a => a.SubjectId).Distinct().AsEnumerable().Union(new[] { primary });
        }
    }
}