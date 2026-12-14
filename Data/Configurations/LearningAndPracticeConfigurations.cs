using System.Data.Entity.ModelConfiguration;
using itexam_v2.Models.Entities;

namespace itexam_v2.Data.Configurations
{
    public class LessonConfiguration : EntityTypeConfiguration<Lesson>
    {
        public LessonConfiguration()
        {
            ToTable("Lessons");
            HasKey(x => x.Id);

            Property(x => x.Title).IsRequired().HasMaxLength(300);
            Property(x => x.Summary).HasMaxLength(1000);
            Property(x => x.ContentHtml).IsRequired().IsMaxLength(); // nvarchar(max)
            Property(x => x.QuizQuestionsJson).IsOptional().IsMaxLength();
            Property(x => x.QuizPassScore).HasPrecision(4, 2);

            HasIndex(x => x.Grade);
            HasIndex(x => x.PracticeTopicId);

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

            HasOptional(x => x.PracticeTopic)
                .WithMany()
                .HasForeignKey(x => x.PracticeTopicId)
                .WillCascadeOnDelete(false);
        }
    }

    public class LessonInteractivePackageConfiguration : EntityTypeConfiguration<LessonInteractivePackage>
    {
        public LessonInteractivePackageConfiguration()
        {
            ToTable("LessonInteractivePackages");
            HasKey(x => x.Id);
            Property(x => x.Html).IsRequired().IsMaxLength();
            Property(x => x.YouTubeVideoId).IsUnicode(false).HasMaxLength(11);
            Property(x => x.Sha256).IsRequired().IsUnicode(false).IsFixedLength().HasMaxLength(64);
            HasIndex(x => new { x.LessonId, x.Version }).IsUnique();
            HasRequired(x => x.Lesson).WithMany().HasForeignKey(x => x.LessonId).WillCascadeOnDelete(true);
        }
    }

    public class LessonInteractiveCheckpointConfiguration : EntityTypeConfiguration<LessonInteractiveCheckpoint>
    {
        public LessonInteractiveCheckpointConfiguration()
        {
            ToTable("LessonInteractiveCheckpoints");
            HasKey(x => x.Id);
            Property(x => x.Key).IsRequired().IsUnicode(false).HasMaxLength(64);
            Property(x => x.Prompt).IsRequired().HasMaxLength(500);
            Property(x => x.AnswerJson).IsRequired().HasMaxLength(2000);
            Property(x => x.VideoOptionsJson).HasMaxLength(2000);
            HasIndex(x => new { x.PackageId, x.Key }).IsUnique();
            HasRequired(x => x.Package).WithMany(x => x.Checkpoints).HasForeignKey(x => x.PackageId).WillCascadeOnDelete(true);
        }
    }

    public class StudentLessonCheckpointConfiguration : EntityTypeConfiguration<StudentLessonCheckpoint>
    {
        public StudentLessonCheckpointConfiguration()
        {
            ToTable("StudentLessonCheckpoints");
            HasKey(x => new { x.CheckpointId, x.StudentId });
            HasRequired(x => x.Checkpoint).WithMany().HasForeignKey(x => x.CheckpointId).WillCascadeOnDelete(true);
            HasRequired(x => x.Student).WithMany().HasForeignKey(x => x.StudentId).WillCascadeOnDelete(false);
        }
    }

    public class StudentLessonQuizAttemptConfiguration : EntityTypeConfiguration<StudentLessonQuizAttempt>
    {
        public StudentLessonQuizAttemptConfiguration()
        {
            ToTable("StudentLessonQuizAttempts");
            HasKey(x => x.Id);

            Property(x => x.AnswersJson).IsOptional().IsMaxLength();
            Property(x => x.Score).HasPrecision(5, 2);

            HasIndex(x => new { x.LessonId, x.StudentId });
            HasIndex(x => new { x.StudentId, x.SubmittedAt });

            HasRequired(x => x.Lesson)
                .WithMany(l => l.QuizAttempts)
                .HasForeignKey(x => x.LessonId)
                .WillCascadeOnDelete(true);

            HasRequired(x => x.Student)
                .WithMany()
                .HasForeignKey(x => x.StudentId)
                .WillCascadeOnDelete(false);
        }
    }

    public class StudentLessonConfiguration : EntityTypeConfiguration<StudentLesson>
    {
        public StudentLessonConfiguration()
        {
            ToTable("StudentLessons");
            HasKey(x => x.Id);

            // Mỗi học sinh chỉ có 1 dòng theo dõi tiến độ cho 1 bài học
            HasIndex(x => new { x.LessonId, x.StudentId }).IsUnique();

            HasRequired(x => x.Lesson)
                .WithMany(l => l.StudentLessons)
                .HasForeignKey(x => x.LessonId)
                .WillCascadeOnDelete(true);

            HasRequired(x => x.Student)
                .WithMany()
                .HasForeignKey(x => x.StudentId)
                .WillCascadeOnDelete(false);
        }
    }

    public class StudentLessonNoteConfiguration : EntityTypeConfiguration<StudentLessonNote>
    {
        public StudentLessonNoteConfiguration()
        {
            ToTable("StudentLessonNotes");
            HasKey(x => x.Id);

            Property(x => x.Title).IsRequired().HasMaxLength(200);
            Property(x => x.Content).IsRequired().HasMaxLength(2000);
            Property(x => x.CreatedAtUtc).HasColumnType("datetime2");
            Property(x => x.UpdatedAtUtc).HasColumnType("datetime2");

            HasIndex(x => new { x.StudentId, x.LessonId, x.UpdatedAtUtc });
            HasIndex(x => new { x.StudentId, x.UpdatedAtUtc });

            HasRequired(x => x.Lesson)
                .WithMany(l => l.StudentNotes)
                .HasForeignKey(x => x.LessonId)
                .WillCascadeOnDelete(true);

            HasRequired(x => x.Student)
                .WithMany()
                .HasForeignKey(x => x.StudentId)
                .WillCascadeOnDelete(false);
        }
    }

    public class PracticeTopicConfiguration : EntityTypeConfiguration<PracticeTopic>
    {
        public PracticeTopicConfiguration()
        {
            ToTable("PracticeTopics");
            HasKey(x => x.Id);

            Property(x => x.Title).IsRequired().HasMaxLength(300);
            Property(x => x.InstructionsHtml).IsMaxLength();
            Property(x => x.InstructionFileId).HasMaxLength(128).IsUnicode(false);
            Property(x => x.InstructionFileName).HasMaxLength(200);
            Property(x => x.TemplateFileId).HasMaxLength(128).IsUnicode(false);
            Property(x => x.UploadedTemplateName).HasMaxLength(200);

            HasIndex(x => x.Grade);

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

    public class StudentPracticeConfiguration : EntityTypeConfiguration<StudentPractice>
    {
        public StudentPracticeConfiguration()
        {
            ToTable("StudentPractices");
            HasKey(x => x.Id);

            Property(x => x.PracticeTitle).IsRequired().HasMaxLength(300);
            Property(x => x.CloudFileId).IsRequired().HasMaxLength(128).IsUnicode(false);
            Property(x => x.FileUrl).IsRequired().HasMaxLength(500);
            Property(x => x.EmbedUrl).IsRequired().HasMaxLength(500);
            Property(x => x.PermissionId).HasMaxLength(64).IsUnicode(false);
            Property(x => x.TeacherComment).HasMaxLength(1000);
            Property(x => x.DrawingFileId).HasMaxLength(128).IsUnicode(false);

            HasIndex(x => x.CloudFileId);
            HasIndex(x => new { x.StudentId, x.Status });
            HasIndex(x => x.ClassId);

            HasOptional(x => x.Topic)
                .WithMany(t => t.StudentPractices)
                .HasForeignKey(x => x.TopicId)
                .WillCascadeOnDelete(false);

            HasRequired(x => x.Student)
                .WithMany()
                .HasForeignKey(x => x.StudentId)
                .WillCascadeOnDelete(false);

            HasOptional(x => x.SchoolClass)
                .WithMany()
                .HasForeignKey(x => x.ClassId)
                .WillCascadeOnDelete(false);
            Property(x => x.Score).IsOptional().HasPrecision(4, 2);
            Property(x => x.TeacherFeedback).IsOptional().HasMaxLength(1000);

            HasOptional(x => x.GradedByUser)
                .WithMany()
                .HasForeignKey(x => x.GradedByUserId)
                .WillCascadeOnDelete(false);
        }
    }

    public class PracticeDriveFolderConfiguration : EntityTypeConfiguration<PracticeDriveFolder>
    {
        public PracticeDriveFolderConfiguration()
        {
            ToTable("PracticeDriveFolders");
            HasKey(x => x.Id);

            Property(x => x.FolderKey).IsRequired().HasMaxLength(200).IsUnicode(false);
            Property(x => x.FolderId).IsRequired().HasMaxLength(128).IsUnicode(false);
            HasIndex(x => x.FolderKey).IsUnique();
        }
    }

    public class StudentPracticeImageConfiguration : EntityTypeConfiguration<StudentPracticeImage>
    {
        public StudentPracticeImageConfiguration()
        {
            ToTable("StudentPracticeImages");
            HasKey(x => x.PracticeId);

            Property(x => x.Content).IsRequired().IsMaxLength();
            Property(x => x.ContentType).IsRequired().HasMaxLength(100);

            HasRequired(x => x.Practice)
                .WithOptional()
                .WillCascadeOnDelete(true);
        }
    }

    public class PracticeGradingGrantConfiguration : EntityTypeConfiguration<PracticeGradingGrant>
    {
        public PracticeGradingGrantConfiguration()
        {
            ToTable("PracticeGradingGrants");
            HasKey(x => x.Id);

            Property(x => x.TeacherGoogleEmail).IsRequired().HasMaxLength(256);
            Property(x => x.CloudFileId).IsRequired().HasMaxLength(200).IsUnicode(false);
            Property(x => x.DrivePermissionId).IsRequired().HasMaxLength(200).IsUnicode(false);
            Property(x => x.GrantedAtUtc).HasColumnType("datetime2");
            Property(x => x.ExpiresAtUtc).HasColumnType("datetime2");
            Property(x => x.RevocationRequestedAtUtc).HasColumnType("datetime2");
            Property(x => x.RevokedAtUtc).HasColumnType("datetime2");
            Property(x => x.RevocationReason).HasMaxLength(200);

            HasIndex(x => new { x.TeacherUserId, x.RevokedAtUtc });
            HasIndex(x => new { x.StudentId, x.RevokedAtUtc });
            HasIndex(x => new { x.CloudFileId, x.TeacherUserId, x.RevokedAtUtc });
        }
    }

    public class PracticeDriveJobConfiguration : EntityTypeConfiguration<PracticeDriveJob>
    {
        public PracticeDriveJobConfiguration()
        {
            ToTable("PracticeDriveJobs");
            HasKey(x => x.Id);

            Property(x => x.TemplateFileId).HasMaxLength(128).IsUnicode(false);
            Property(x => x.FileName).HasMaxLength(300);
            Property(x => x.StudentEmail).HasMaxLength(256);
            Property(x => x.DriveRequestKey).HasMaxLength(64).IsUnicode(false);
            Property(x => x.AvailableAtUtc).HasColumnType("datetime2");
            Property(x => x.LeaseUntilUtc).HasColumnType("datetime2");
            Property(x => x.FailedAtUtc).HasColumnType("datetime2");
            Property(x => x.CreatedAtUtc).HasColumnType("datetime2");
            Property(x => x.LastError).HasMaxLength(500);

            HasIndex(x => new { x.Kind, x.TargetId }).IsUnique();
            HasIndex(x => new { x.AvailableAtUtc, x.LeaseUntilUtc });
        }
    }
}
