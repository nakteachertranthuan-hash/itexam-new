using System.Data.Entity.ModelConfiguration;
using itexam_v2.Models.Entities;

namespace itexam_v2.Data.Configurations
{
    public class ExamSchoolAssignmentConfiguration : EntityTypeConfiguration<ExamSchoolAssignment>
    {
        public ExamSchoolAssignmentConfiguration()
        {
            ToTable("ExamSchoolAssignments");
            HasIndex(x => x.BatchId);
            HasIndex(x => x.ExamId);
            Property(x => x.AppliedAtUtc).HasColumnType("datetime2");
            Property(x => x.EvidenceNote).IsRequired().HasMaxLength(500);
        }
    }

    public class QuestionConfiguration : EntityTypeConfiguration<Question>
    {
        public QuestionConfiguration()
        {
            ToTable("Questions");
            HasKey(x => x.Id);

            Property(x => x.ContentHtml).IsRequired().IsMaxLength();
            Property(x => x.OptionsJson).IsRequired().IsMaxLength();
            Property(x => x.UploadedTemplateName).HasMaxLength(200);
            Property(x => x.AnswerKeyJson).IsRequired().IsMaxLength();
            Property(x => x.ExplanationHtml).IsMaxLength();

            // Index phục vụ lọc câu hỏi nhanh theo Khối và Loại câu hỏi
            HasIndex(x => new { x.Grade, x.QuestionType, x.IsActive });

            HasRequired(x => x.CreatedByUser)
                .WithMany()
                .HasForeignKey(x => x.CreatedByUserId)
                .WillCascadeOnDelete(false);
            HasOptional(x => x.School)
                .WithMany()
                .HasForeignKey(x => x.SchoolId)
                .WillCascadeOnDelete(false);

            HasRequired(x => x.Subject)
                .WithMany()
                .HasForeignKey(x => x.SubjectId)
                .WillCascadeOnDelete(false);
        }
    }

    public class ExamConfiguration : EntityTypeConfiguration<Exam>
    {
        public ExamConfiguration()
        {
            ToTable("Exams");
            HasKey(x => x.Id);

            Property(x => x.Title).IsRequired().HasMaxLength(300);
            Property(x => x.Description).HasMaxLength(1000);
            Property(x => x.AccessCode).IsOptional().HasMaxLength(50);
            Property(x => x.QuestionMatrixJson).IsOptional().HasMaxLength(500);

            HasIndex(x => new { x.Grade, x.IsPublished });

            HasRequired(x => x.CreatedByUser)
                .WithMany()
                .HasForeignKey(x => x.CreatedByUserId)
                .WillCascadeOnDelete(false);

            HasOptional(x => x.School)
                .WithMany()
                .HasForeignKey(x => x.SchoolId)
                .WillCascadeOnDelete(false);

            HasRequired(x => x.Subject)
                .WithMany()
                .HasForeignKey(x => x.SubjectId)
                .WillCascadeOnDelete(false);
        }
    }

    public class ExamQuestionConfiguration : EntityTypeConfiguration<ExamQuestion>
    {
        public ExamQuestionConfiguration()
        {
            ToTable("ExamQuestions");

            // Khóa chính phức hợp (Composite Primary Key) cho quan hệ N-N giữa Đề thi và Câu hỏi
            HasKey(x => new { x.ExamId, x.QuestionId });

            Property(x => x.Score).HasPrecision(6, 3);

            HasRequired(x => x.Exam)
                .WithMany(e => e.ExamQuestions)
                .HasForeignKey(x => x.ExamId)
                .WillCascadeOnDelete(true);

            HasRequired(x => x.Question)
                .WithMany(q => q.ExamQuestions)
                .HasForeignKey(x => x.QuestionId)
                .WillCascadeOnDelete(false);
        }
    }

    public class ExamAttemptConfiguration : EntityTypeConfiguration<ExamAttempt>
    {
        public ExamAttemptConfiguration()
        {
            ToTable("ExamAttempts");
            HasKey(x => x.Id);

            Property(x => x.TotalScore).HasPrecision(6, 3);
            Property(x => x.TeacherFeedback).HasMaxLength(1000);
            Property(x => x.VoidReason).HasMaxLength(1000);

            HasIndex(x => new { x.ExamId, x.StudentId });
            HasIndex(x => x.ClassId);

            HasRequired(x => x.Exam)
                .WithMany(e => e.ExamAttempts)
                .HasForeignKey(x => x.ExamId)
                .WillCascadeOnDelete(false);

            HasRequired(x => x.Student)
                .WithMany()
                .HasForeignKey(x => x.StudentId)
                .WillCascadeOnDelete(false);

            HasOptional(x => x.SchoolClass)
                .WithMany()
                .HasForeignKey(x => x.ClassId)
                .WillCascadeOnDelete(false);
        }
    }

    public class ExamFocusEventConfiguration : EntityTypeConfiguration<ExamFocusEvent>
    {
        public ExamFocusEventConfiguration()
        {
            ToTable("ExamFocusEvents");
            HasKey(x => x.Id);

            Property(x => x.ClientEventId).IsRequired().HasMaxLength(64);
            Property(x => x.EventType).IsRequired().HasMaxLength(32);
            Property(x => x.OccurredAtUtc).HasColumnType("datetime2");
            Property(x => x.Note).HasMaxLength(250);

            HasIndex(x => new { x.ExamAttemptId, x.ClientEventId }).IsUnique();

            HasRequired(x => x.ExamAttempt)
                .WithMany(a => a.FocusEvents)
                .HasForeignKey(x => x.ExamAttemptId)
                .WillCascadeOnDelete(true);
        }
    }

    public class ExamAttemptAnswerConfiguration : EntityTypeConfiguration<ExamAttemptAnswer>
    {
        public ExamAttemptAnswerConfiguration()
        {
            ToTable("ExamAttemptAnswers");
            HasKey(x => x.Id);

            Property(x => x.StudentAnswerJson).IsMaxLength();
            Property(x => x.EarnedScore).HasPrecision(6, 3);
            Property(x => x.MaxScoreAtStart).HasPrecision(6, 3);
            Property(x => x.TeacherFeedback).HasMaxLength(2000);
            Property(x => x.ContentHtmlAtStart).IsMaxLength();
            Property(x => x.OptionsJsonAtStart).IsMaxLength();
            Property(x => x.AnswerKeyJsonAtStart).IsMaxLength();
            Property(x => x.ExplanationHtmlAtStart).IsMaxLength();

            // Trong 1 lượt làm bài, mỗi câu hỏi chỉ có 1 bản ghi trả lời duy nhất
            HasIndex(x => new { x.AttemptId, x.QuestionId }).IsUnique();

            HasRequired(x => x.Attempt)
                .WithMany(a => a.Answers)
                .HasForeignKey(x => x.AttemptId)
                .WillCascadeOnDelete(true);

            HasRequired(x => x.Question)
                .WithMany()
                .HasForeignKey(x => x.QuestionId)
                .WillCascadeOnDelete(false);
        }
    }

    public class ExamPracticeArtifactConfiguration : EntityTypeConfiguration<ExamPracticeArtifact>
    {
        public ExamPracticeArtifactConfiguration()
        {
            ToTable("ExamPracticeArtifacts");
            HasKey(x => x.Id);

            Property(x => x.CloudFileId).HasMaxLength(200);
            Property(x => x.PermissionId).HasMaxLength(200);
            Property(x => x.EditUrl).HasMaxLength(1000);
            Property(x => x.DriveVerifiedRevisionId).HasMaxLength(200);
            Property(x => x.SubmittedViewerVerifiedAtUtc).HasColumnType("datetime2");
            Property(x => x.SubmittedViewerError).HasMaxLength(500);
            Property(x => x.Content).IsMaxLength();
            Property(x => x.ContentType).HasMaxLength(100);
            Property(x => x.CaptureError).HasMaxLength(500);
            Property(x => x.DrawingFileId).HasMaxLength(128).IsUnicode(false);

            HasIndex(x => new { x.AttemptId, x.QuestionId }).IsUnique();
            HasIndex(x => new { x.SchoolId, x.StudentId });

            HasRequired(x => x.Attempt)
                .WithMany()
                .HasForeignKey(x => x.AttemptId)
                .WillCascadeOnDelete(true);

            HasRequired(x => x.Question)
                .WithMany()
                .HasForeignKey(x => x.QuestionId)
                .WillCascadeOnDelete(false);
        }
    }

    public class ExamPracticeCaptureJobConfiguration : EntityTypeConfiguration<ExamPracticeCaptureJob>
    {
        public ExamPracticeCaptureJobConfiguration()
        {
            ToTable("ExamPracticeCaptureJobs");
            HasKey(x => x.ArtifactId);
            Property(x => x.AvailableAtUtc).HasColumnType("datetime2");
            Property(x => x.LeaseUntilUtc).HasColumnType("datetime2");
            Property(x => x.FailedAtUtc).HasColumnType("datetime2");
            HasIndex(x => new { x.AvailableAtUtc, x.LeaseUntilUtc });
            HasRequired(x => x.Artifact).WithOptional().WillCascadeOnDelete(true);
        }
    }

    public class QuestionIssueReportConfiguration : EntityTypeConfiguration<QuestionIssueReport>
    {
        public QuestionIssueReportConfiguration()
        {
            ToTable("QuestionIssueReports");
            HasKey(x => x.Id);

            Property(x => x.Description).IsRequired().HasMaxLength(1000);
            Property(x => x.TeacherNote).HasMaxLength(1000);
            Property(x => x.CreatedAtUtc).HasColumnType("datetime2");
            Property(x => x.ResolvedAtUtc).HasColumnType("datetime2");

            HasIndex(x => new { x.SchoolId, x.Status, x.CreatedAtUtc });
            HasIndex(x => new { x.ReporterStudentId, x.QuestionId, x.Status });

            HasRequired(x => x.Question)
                .WithMany()
                .HasForeignKey(x => x.QuestionId)
                .WillCascadeOnDelete(false);

            HasOptional(x => x.Exam)
                .WithMany()
                .HasForeignKey(x => x.ExamId)
                .WillCascadeOnDelete(false);

            HasOptional(x => x.Attempt)
                .WithMany()
                .HasForeignKey(x => x.AttemptId)
                .WillCascadeOnDelete(false);

            HasRequired(x => x.ReporterStudent)
                .WithMany()
                .HasForeignKey(x => x.ReporterStudentId)
                .WillCascadeOnDelete(false);

            HasOptional(x => x.ResolvedByTeacher)
                .WithMany()
                .HasForeignKey(x => x.ResolvedByTeacherId)
                .WillCascadeOnDelete(false);
        }
    }

    public class StudentWrongQuestionProgressConfiguration : EntityTypeConfiguration<StudentWrongQuestionProgress>
    {
        public StudentWrongQuestionProgressConfiguration()
        {
            ToTable("StudentWrongQuestionProgresses");
            HasKey(x => x.Id);

            Property(x => x.LastWrongAtUtc).HasColumnType("datetime2");
            Property(x => x.LastPracticedAtUtc).HasColumnType("datetime2");

            HasIndex(x => new { x.StudentId, x.QuestionId }).IsUnique();
            HasIndex(x => new { x.StudentId, x.IsMastered });

            HasRequired(x => x.Student)
                .WithMany()
                .HasForeignKey(x => x.StudentId)
                .WillCascadeOnDelete(false);

            HasRequired(x => x.Question)
                .WithMany()
                .HasForeignKey(x => x.QuestionId)
                .WillCascadeOnDelete(false);
        }
    }
}
