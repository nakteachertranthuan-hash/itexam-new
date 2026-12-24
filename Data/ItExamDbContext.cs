using System.Data.Entity;
using System.Data.Entity.ModelConfiguration.Conventions;
using itexam_v2.Data.Configurations;
using itexam_v2.Models.Entities;

namespace itexam_v2.Data
{
    /// <summary>
    /// DbContext chính của hệ thống itexam_v2 sử dụng Entity Framework 6 Code-First.
    /// </summary>
    public class ItExamDbContext : DbContext
    {
        /// <summary>
        /// Sử dụng chuỗi kết nối có tên "ItExamDbConnection" trong Web.config.
        /// </summary>
        public ItExamDbContext() : base("name=ItExamDbConnection")
        {
            // Tắt LazyLoading mặc định để kiểm soát hiệu năng truy vấn SQL tường minh qua .Include()
            Configuration.LazyLoadingEnabled = false;
            Configuration.ProxyCreationEnabled = false;
        }

        // 1. Phân hệ Tổ chức & Tài khoản
        public DbSet<School> Schools { get; set; }
        public DbSet<SchoolClass> Classes { get; set; }
        public DbSet<AppUser> Users { get; set; }
        public DbSet<UserLogin> UserLogins { get; set; }
        public DbSet<PasswordResetToken> PasswordResetTokens { get; set; }
        public DbSet<LoginTransferRequest> LoginTransferRequests { get; set; }

        // 2. Phân hệ Học tập
        public DbSet<Lesson> Lessons { get; set; }
        public DbSet<LessonInteractivePackage> LessonInteractivePackages { get; set; }
        public DbSet<LessonInteractiveCheckpoint> LessonInteractiveCheckpoints { get; set; }
        public DbSet<StudentLessonCheckpoint> StudentLessonCheckpoints { get; set; }
        public DbSet<StudentLesson> StudentLessons { get; set; }
        public DbSet<StudentLessonQuizAttempt> StudentLessonQuizAttempts { get; set; }
        public DbSet<StudentLessonNote> StudentLessonNotes { get; set; }

        // 3. Phân hệ Thực hành Cloud
        public DbSet<PracticeTopic> PracticeTopics { get; set; }
        public DbSet<StudentPractice> StudentPractices { get; set; }
        public DbSet<StudentPracticeImage> StudentPracticeImages { get; set; }
        public DbSet<PracticeDriveFolder> PracticeDriveFolders { get; set; }
        public DbSet<PracticeGradingGrant> PracticeGradingGrants { get; set; }
        public DbSet<PracticeDriveJob> PracticeDriveJobs { get; set; }

        // 4. Phân hệ Ngân hàng câu hỏi & Kiểm tra
        public DbSet<Question> Questions { get; set; }
        public DbSet<Exam> Exams { get; set; }
        public DbSet<ExamSchoolAssignment> ExamSchoolAssignments { get; set; }
        public DbSet<ExamQuestion> ExamQuestions { get; set; }
        public DbSet<ExamAttempt> ExamAttempts { get; set; }
        public DbSet<ExamFocusEvent> ExamFocusEvents { get; set; }
        public DbSet<ExamAttemptAnswer> ExamAttemptAnswers { get; set; }
        public DbSet<ExamPracticeArtifact> ExamPracticeArtifacts { get; set; }
        public DbSet<ExamPracticeCaptureJob> ExamPracticeCaptureJobs { get; set; }
        public DbSet<StudentWrongQuestionProgress> StudentWrongQuestionProgresses { get; set; }
        public DbSet<QuestionIssueReport> QuestionIssueReports { get; set; }
        public DbSet<Subject> Subjects { get; set; }
        public DbSet<TeacherClassAssignment> TeacherClassAssignments { get; set; }
        public DbSet<StudentClassHistory> StudentClassHistories { get; set; }

        protected override void OnModelCreating(DbModelBuilder modelBuilder)
        {
            // Chặn tự động đổi tên bảng sang số nhiều và tắt xóa dây chuyền mặc định
            modelBuilder.Conventions.Remove<PluralizingTableNameConvention>();
            modelBuilder.Conventions.Remove<OneToManyCascadeDeleteConvention>();

            // Nạp toàn bộ các lớp cấu hình Fluent API
            modelBuilder.Configurations.Add(new SchoolConfiguration());
            modelBuilder.Configurations.Add(new SchoolClassConfiguration());
            modelBuilder.Configurations.Add(new AppUserConfiguration());
            modelBuilder.Configurations.Add(new UserLoginConfiguration());
            modelBuilder.Configurations.Add(new PasswordResetTokenConfiguration());
            modelBuilder.Configurations.Add(new LoginTransferRequestConfiguration());

            modelBuilder.Configurations.Add(new LessonConfiguration());
            modelBuilder.Configurations.Add(new LessonInteractivePackageConfiguration());
            modelBuilder.Configurations.Add(new LessonInteractiveCheckpointConfiguration());
            modelBuilder.Configurations.Add(new StudentLessonCheckpointConfiguration());
            modelBuilder.Configurations.Add(new StudentLessonConfiguration());
            modelBuilder.Configurations.Add(new StudentLessonQuizAttemptConfiguration());
            modelBuilder.Configurations.Add(new StudentLessonNoteConfiguration());
            modelBuilder.Configurations.Add(new PracticeTopicConfiguration());
            modelBuilder.Configurations.Add(new StudentPracticeConfiguration());
            modelBuilder.Configurations.Add(new StudentPracticeImageConfiguration());
            modelBuilder.Configurations.Add(new PracticeDriveFolderConfiguration());
            modelBuilder.Configurations.Add(new PracticeGradingGrantConfiguration());

            modelBuilder.Configurations.Add(new QuestionConfiguration());
            modelBuilder.Configurations.Add(new ExamConfiguration());
            modelBuilder.Configurations.Add(new ExamSchoolAssignmentConfiguration());
            modelBuilder.Configurations.Add(new ExamQuestionConfiguration());
            modelBuilder.Configurations.Add(new ExamAttemptConfiguration());
            modelBuilder.Configurations.Add(new ExamFocusEventConfiguration());
            modelBuilder.Configurations.Add(new ExamAttemptAnswerConfiguration());
            modelBuilder.Configurations.Add(new ExamPracticeArtifactConfiguration());
            modelBuilder.Configurations.Add(new ExamPracticeCaptureJobConfiguration());
            modelBuilder.Configurations.Add(new PracticeDriveJobConfiguration());
            modelBuilder.Configurations.Add(new StudentWrongQuestionProgressConfiguration());
            modelBuilder.Configurations.Add(new QuestionIssueReportConfiguration());

            modelBuilder.Configurations.Add(new SubjectConfiguration());
            modelBuilder.Configurations.Add(new TeacherClassAssignmentConfiguration());
            modelBuilder.Configurations.Add(new StudentClassHistoryConfiguration());

            base.OnModelCreating(modelBuilder);
        }
    }
}