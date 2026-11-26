using itexam_v2.Models.Entities;
using System.ComponentModel.DataAnnotations.Schema;
using System.Data.Entity.Infrastructure.Annotations;
using System.Data.Entity.ModelConfiguration;

namespace itexam_v2.Data.Configurations
{
    public class SchoolConfiguration : EntityTypeConfiguration<School>
    {
        public SchoolConfiguration()
        {
            ToTable("Schools");
            HasKey(x => x.Id);

            Property(x => x.SchoolCode).IsRequired().HasMaxLength(50);
            Property(x => x.SchoolName).IsRequired().HasMaxLength(250);
            Property(x => x.Address).HasMaxLength(500);

            HasIndex(x => x.SchoolCode).IsUnique();
        }
    }

    public class SchoolClassConfiguration : EntityTypeConfiguration<SchoolClass>
    {
        public SchoolClassConfiguration()
        {
            ToTable("Classes");
            HasKey(x => x.Id);

            Property(x => x.ClassName).IsRequired().HasMaxLength(50);
            Property(x => x.Grade).IsRequired();
            Property(x => x.SchoolYear).IsRequired().HasMaxLength(20);

            HasRequired(x => x.School)
                .WithMany(s => s.Classes)
                .HasForeignKey(x => x.SchoolId)
                .WillCascadeOnDelete(false);
        }
    }

    public class AppUserConfiguration : EntityTypeConfiguration<AppUser>
    {
        public AppUserConfiguration()
        {
            ToTable("Users");
            HasKey(x => x.Id);

            Property(x => x.Username).IsRequired().HasMaxLength(100);
            Property(x => x.PasswordHash).IsOptional().HasMaxLength(500);
            Property(x => x.FullName).IsRequired().HasMaxLength(150);
            Property(x => x.Email).IsRequired().HasMaxLength(150);
            Property(x => x.SecurityStamp).IsRequired().HasMaxLength(64).IsUnicode(false);
            Property(x => x.ActiveSessionStamp).HasMaxLength(64).IsUnicode(false);
            Property(x => x.ActivationCodeHash).HasMaxLength(200).IsUnicode(false);
            Property(x => x.AvatarKey).IsOptional().HasMaxLength(255).IsUnicode(false);

            HasIndex(x => x.Username).IsUnique();
            HasIndex(x => x.Email).IsUnique();

            HasOptional(x => x.School)
                .WithMany(s => s.Users)
                .HasForeignKey(x => x.SchoolId)
                .WillCascadeOnDelete(false);

            HasOptional(x => x.SchoolClass)
                .WithMany(c => c.Students)
                .HasForeignKey(x => x.ClassId)
                .WillCascadeOnDelete(false);
            HasOptional(x => x.Subject)
                .WithMany(s => s.Teachers)
                .HasForeignKey(x => x.SubjectId)
                .WillCascadeOnDelete(false);
        }
    }

    public class UserLoginConfiguration : EntityTypeConfiguration<UserLogin>
    {
        public UserLoginConfiguration()
        {
            ToTable("UserLogins");
            HasKey(x => x.Id);

            Property(x => x.Provider).IsRequired();
            Property(x => x.ProviderKey).IsRequired().HasMaxLength(128).IsUnicode(false);
            Property(x => x.ProviderEmail).HasMaxLength(150);

            // Đảm bảo 1 tài khoản Google (Provider + ProviderKey) chỉ liên kết với 1 User duy nhất
            HasIndex(x => new { x.Provider, x.ProviderKey }).IsUnique();

            HasRequired(x => x.User)
                .WithMany(u => u.UserLogins)
                .HasForeignKey(x => x.UserId)
                .WillCascadeOnDelete(true);
        }
    }

    public class LoginTransferRequestConfiguration : EntityTypeConfiguration<LoginTransferRequest>
    {
        public LoginTransferRequestConfiguration()
        {
            ToTable("LoginTransferRequests");
            HasKey(x => x.Id);
            Property(x => x.TokenHash).IsRequired().HasMaxLength(64).IsUnicode(false);
            Property(x => x.ExpectedStamp).IsRequired().HasMaxLength(64).IsUnicode(false);
            Property(x => x.GoogleSubject).HasMaxLength(128).IsUnicode(false);
            Property(x => x.GoogleEmail).HasMaxLength(150);
            Property(x => x.IpAddress).HasMaxLength(64);
            Property(x => x.UserAgent).HasMaxLength(512);
            Property(x => x.CodeHash).HasMaxLength(64).IsUnicode(false);
            Property(x => x.CodeEmail).HasMaxLength(150);
            HasIndex(x => x.TokenHash).IsUnique();
            HasIndex(x => new { x.UserId, x.Status, x.ExpiresAt });
            HasRequired(x => x.User).WithMany().HasForeignKey(x => x.UserId).WillCascadeOnDelete(true);
        }
    }

    public class PasswordResetTokenConfiguration : EntityTypeConfiguration<PasswordResetToken>
    {
        public PasswordResetTokenConfiguration()
        {
            ToTable("PasswordResetTokens");
            HasKey(x => x.Id);

            Property(x => x.VerifiedEmail).IsRequired().HasMaxLength(255);
            Property(x => x.CodeHash).IsRequired().HasMaxLength(128).IsUnicode(false);
            Property(x => x.ResetSessionTokenHash).IsOptional().HasMaxLength(128).IsUnicode(false);

            HasIndex(x => new { x.UserId, x.IsRevoked, x.UsedAtUtc });
            HasIndex(x => x.ResetSessionTokenHash);

            HasRequired(x => x.User)
                .WithMany(u => u.PasswordResetTokens)
                .HasForeignKey(x => x.UserId)
                .WillCascadeOnDelete(true);
        }
    }
    public class SubjectConfiguration : EntityTypeConfiguration<Subject>
    {
        public SubjectConfiguration()
        {
            ToTable("Subjects");
            HasKey(x => x.Id);

            Property(x => x.SubjectCode)
                .IsRequired()
                .HasMaxLength(30)
                .HasColumnAnnotation(
                    IndexAnnotation.AnnotationName,
                    new IndexAnnotation(new IndexAttribute("UX_Subjects_SubjectCode") { IsUnique = true }));

            Property(x => x.SubjectName)
                .IsRequired()
                .HasMaxLength(150);

            Property(x => x.IsActive).IsRequired();
            Property(x => x.CreatedAt).IsRequired();
        }
    }

    public class TeacherClassAssignmentConfiguration : EntityTypeConfiguration<TeacherClassAssignment>
    {
        public TeacherClassAssignmentConfiguration()
        {
            ToTable("TeacherClassAssignments");
            HasKey(x => x.Id);

            Property(x => x.TeacherId)
                .IsRequired()
                .HasColumnAnnotation(
                    IndexAnnotation.AnnotationName,
                    new IndexAnnotation(new IndexAttribute("UX_TeacherClassAssignment_Scope", 1) { IsUnique = true }));

            Property(x => x.ClassId)
                .IsRequired()
                .HasColumnAnnotation(
                    IndexAnnotation.AnnotationName,
                    new IndexAnnotation(new IndexAttribute("UX_TeacherClassAssignment_Scope", 2) { IsUnique = true }));

            Property(x => x.SubjectId)
                .IsRequired()
                .HasColumnAnnotation(
                    IndexAnnotation.AnnotationName,
                    new IndexAnnotation(new IndexAttribute("UX_TeacherClassAssignment_Scope", 3) { IsUnique = true }));

            Property(x => x.SchoolYear)
                .IsRequired()
                .HasMaxLength(20)
                .HasColumnAnnotation(
                    IndexAnnotation.AnnotationName,
                    new IndexAnnotation(new IndexAttribute("UX_TeacherClassAssignment_Scope", 4) { IsUnique = true }));

            Property(x => x.IsActive).IsRequired();
            Property(x => x.AssignedAt).IsRequired();

            HasRequired(x => x.Teacher)
                .WithMany(u => u.TeacherAssignments)
                .HasForeignKey(x => x.TeacherId)
                .WillCascadeOnDelete(false);

            HasRequired(x => x.SchoolClass)
                .WithMany(c => c.TeacherAssignments)
                .HasForeignKey(x => x.ClassId)
                .WillCascadeOnDelete(false);

            HasRequired(x => x.Subject)
                .WithMany(s => s.TeacherAssignments)
                .HasForeignKey(x => x.SubjectId)
                .WillCascadeOnDelete(false);

            HasOptional(x => x.AssignedByUser)
                .WithMany()
                .HasForeignKey(x => x.AssignedByUserId)
                .WillCascadeOnDelete(false);
        }
    }

    public class StudentClassHistoryConfiguration : EntityTypeConfiguration<StudentClassHistory>
    {
        public StudentClassHistoryConfiguration()
        {
            ToTable("StudentClassHistories");
            HasKey(x => x.Id);

            Property(x => x.SchoolYear).IsRequired().HasMaxLength(20);
            Property(x => x.RolloverBatchId).HasMaxLength(64).IsUnicode(false);
            Property(x => x.Note).HasMaxLength(500);

            HasIndex(x => new { x.ClassId, x.SchoolYear });
            HasIndex(x => new { x.StudentId, x.EffectiveFrom });
            HasIndex(x => new { x.SchoolId, x.SchoolYear });

            HasRequired(x => x.Student)
                .WithMany(u => u.ClassHistories)
                .HasForeignKey(x => x.StudentId)
                .WillCascadeOnDelete(false);

            HasRequired(x => x.SchoolClass)
                .WithMany(c => c.ClassHistories)
                .HasForeignKey(x => x.ClassId)
                .WillCascadeOnDelete(false);

            HasRequired(x => x.School)
                .WithMany()
                .HasForeignKey(x => x.SchoolId)
                .WillCascadeOnDelete(false);

            HasOptional(x => x.CreatedByUser)
                .WithMany()
                .HasForeignKey(x => x.CreatedByUserId)
                .WillCascadeOnDelete(false);
        }
    }
}