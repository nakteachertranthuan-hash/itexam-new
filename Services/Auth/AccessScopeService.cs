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
        Task<List<int>> GetAccessibleClassIdsAsync(UserSessionModel currentUser);

        /// <summary>
        /// Kiểm tra người dùng có quyền xem/chấm bài/khóa tệp của một lớp cụ thể hay không.
        /// </summary>
        Task<bool> CanAccessClassAsync(UserSessionModel currentUser, int classId);

        /// <summary>
        /// Kiểm tra người dùng có quyền xem/chấm bài của một học sinh cụ thể hay không (chống IDOR).
        /// </summary>
        Task<bool> CanAccessStudentAsync(UserSessionModel currentUser, int studentId);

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
            if (IsSystemAdmin(user)) return exams;
            if (user == null || !user.SchoolId.HasValue) return exams.Where(e => false);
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
            IQueryable<PracticeTopic> topics, UserSessionModel user, int teacherSubjectId)
        {
            if (IsSystemAdmin(user))
            {
                return topics;
            }

            if (user == null || (!user.IsAdmin && !user.IsTeacher) || !user.SchoolId.HasValue)
            {
                return topics.Where(t => false);
            }

            topics = PracticeTopicsInSchool(topics, user.SchoolId);
            return user.IsTeacher ? topics.Where(t => t.SubjectId == teacherSubjectId) : topics;
        }

        internal static IQueryable<PracticeTopic> PracticeTopicsInSchool(IQueryable<PracticeTopic> topics, int? schoolId)
        {
            return schoolId.HasValue ? topics.Where(t => t.SchoolId == schoolId) : topics.Where(t => false);
        }

        internal static IQueryable<StudentPractice> StudentPracticesForStaff(
            IQueryable<StudentPractice> practices, UserSessionModel user, int teacherSubjectId)
        {
            if (IsSystemAdmin(user))
            {
                return practices;
            }

            if (user == null || (!user.IsAdmin && !user.IsTeacher) || !user.SchoolId.HasValue)
            {
                return practices.Where(p => false);
            }

            practices = StudentPracticesInSchool(practices, user.SchoolId.Value);
            return user.IsTeacher ? practices.Where(p => p.Topic.SubjectId == teacherSubjectId) : practices;
        }

        public async Task<List<int>> GetAccessibleClassIdsAsync(UserSessionModel currentUser)
        {
            if (currentUser == null)
            {
                return new List<int>();
            }

            if (currentUser.IsAdmin)
            {
                if (!currentUser.SchoolId.HasValue) return null;

                return await ClassesInSchool(_db.Classes.AsNoTracking(), currentUser.SchoolId.Value)
                    .Select(c => c.Id)
                    .ToListAsync();
            }

            if (!currentUser.IsTeacher)
            {
                return new List<int>();
            }

            int subjectId = GetEffectiveTeacherSubjectId(currentUser);

            var query = _db.TeacherClassAssignments
                .AsNoTracking()
                .Where(a => a.TeacherId == currentUser.UserId
                            && a.IsActive
                            && a.SubjectId == subjectId
                            && a.SchoolClass.IsActive);

            if (currentUser.SchoolId.HasValue)
            {
                int teacherSchoolId = currentUser.SchoolId.Value;
                query = query.Where(a => a.SchoolClass.SchoolId == teacherSchoolId);
            }

            return await query
                .Select(a => a.ClassId)
                .Distinct()
                .ToListAsync();
        }

        public async Task<bool> CanAccessClassAsync(UserSessionModel currentUser, int classId)
        {
            if (currentUser == null || classId <= 0)
            {
                return false;
            }

            if (currentUser.IsAdmin)
            {
                return !currentUser.SchoolId.HasValue ||
                    await ClassesInSchool(_db.Classes.AsNoTracking(), currentUser.SchoolId.Value)
                        .AnyAsync(c => c.Id == classId);
            }

            if (!currentUser.IsTeacher)
            {
                return false;
            }

            int subjectId = GetEffectiveTeacherSubjectId(currentUser);

            var query = _db.TeacherClassAssignments
                .AsNoTracking()
                .Where(a => a.TeacherId == currentUser.UserId
                            && a.ClassId == classId
                            && a.SubjectId == subjectId
                            && a.IsActive
                            && a.SchoolClass.IsActive);

            if (currentUser.SchoolId.HasValue)
            {
                int teacherSchoolId = currentUser.SchoolId.Value;
                query = query.Where(a => a.SchoolClass.SchoolId == teacherSchoolId);
            }

            return await query.AnyAsync();
        }

        public async Task<bool> CanAccessStudentAsync(UserSessionModel currentUser, int studentId)
        {
            if (currentUser == null || studentId <= 0)
            {
                return false;
            }

            if (currentUser.IsAdmin)
            {
                return !currentUser.SchoolId.HasValue ||
                    await UsersInSchool(_db.Users.AsNoTracking(), currentUser.SchoolId.Value)
                        .AnyAsync(u => u.Id == studentId && u.Role == UserRole.Student);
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

            if (studentInfo == null || !studentInfo.ClassId.HasValue)
            {
                return false;
            }

            if (currentUser.SchoolId.HasValue && studentInfo.SchoolId != currentUser.SchoolId)
            {
                return false;
            }

            return await CanAccessClassAsync(currentUser, studentInfo.ClassId.Value);
        }

        public bool CanAccessTeachingMaterial(UserSessionModel currentUser, int? resourceSchoolId, int resourceSubjectId)
        {
            if (currentUser == null)
            {
                return false;
            }

            if (currentUser.IsAdmin)
            {
                return CanSchoolAdminReadMaterial(currentUser, resourceSchoolId);
            }

            if (!currentUser.IsTeacher)
            {
                return false;
            }

            int teacherSubjectId = GetEffectiveTeacherSubjectId(currentUser);
            bool subjectMatched = (resourceSubjectId == teacherSubjectId);
            bool schoolMatched = (!resourceSchoolId.HasValue)
                                 || (currentUser.SchoolId.HasValue && resourceSchoolId.Value == currentUser.SchoolId.Value);

            return subjectMatched && schoolMatched;
        }

        public bool CanModifyTeachingMaterial(UserSessionModel currentUser, int? resourceSchoolId, int resourceSubjectId)
        {
            return CanSchoolAdminModifyMaterial(currentUser, resourceSchoolId) &&
                CanAccessTeachingMaterial(currentUser, resourceSchoolId, resourceSubjectId);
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
            return (currentUser != null && currentUser.SubjectId.HasValue && currentUser.SubjectId.Value > 0)
                ? currentUser.SubjectId.Value
                : 1; // Mặc định 1 = Môn Tin học
        }
    }
}