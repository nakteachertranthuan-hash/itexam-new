namespace itexam_v2.Migrations
{
    using System;
    using System.Data.Entity.Migrations;
    
    public partial class InitialItExamV2Schema : DbMigration
    {
        public override void Up()
        {
            CreateTable(
                "dbo.Classes",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        SchoolId = c.Int(nullable: false),
                        ClassName = c.String(nullable: false, maxLength: 50),
                        Grade = c.Int(nullable: false),
                        SchoolYear = c.String(nullable: false, maxLength: 20),
                        IsActive = c.Boolean(nullable: false),
                        CreatedAt = c.DateTime(nullable: false),
                    })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Schools", t => t.SchoolId)
                .Index(t => t.SchoolId);
            
            CreateTable(
                "dbo.Schools",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        SchoolCode = c.String(nullable: false, maxLength: 50),
                        SchoolName = c.String(nullable: false, maxLength: 250),
                        Address = c.String(maxLength: 500),
                        IsActive = c.Boolean(nullable: false),
                        CreatedAt = c.DateTime(nullable: false),
                    })
                .PrimaryKey(t => t.Id)
                .Index(t => t.SchoolCode, unique: true);
            
            CreateTable(
                "dbo.Users",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        Username = c.String(nullable: false, maxLength: 100),
                        PasswordHash = c.String(maxLength: 500),
                        FullName = c.String(nullable: false, maxLength: 150),
                        Email = c.String(nullable: false, maxLength: 150),
                        Role = c.Int(nullable: false),
                        SchoolId = c.Int(),
                        ClassId = c.Int(),
                        SecurityStamp = c.String(nullable: false, maxLength: 64, unicode: false),
                        IsActive = c.Boolean(nullable: false),
                        CreatedAt = c.DateTime(nullable: false),
                        UpdatedAt = c.DateTime(),
                    })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Schools", t => t.SchoolId)
                .ForeignKey("dbo.Classes", t => t.ClassId)
                .Index(t => t.Username, unique: true)
                .Index(t => t.Email, unique: true)
                .Index(t => t.SchoolId)
                .Index(t => t.ClassId);
            
            CreateTable(
                "dbo.UserLogins",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        UserId = c.Int(nullable: false),
                        Provider = c.Int(nullable: false),
                        ProviderKey = c.String(nullable: false, maxLength: 128, unicode: false),
                        ProviderEmail = c.String(maxLength: 150),
                        LinkedAt = c.DateTime(nullable: false),
                    })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Users", t => t.UserId, cascadeDelete: true)
                .Index(t => t.UserId)
                .Index(t => new { t.Provider, t.ProviderKey }, unique: true);
            
            CreateTable(
                "dbo.ExamAttemptAnswers",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        AttemptId = c.Int(nullable: false),
                        QuestionId = c.Int(nullable: false),
                        StudentAnswerJson = c.String(),
                        IsCorrect = c.Boolean(nullable: false),
                        EarnedScore = c.Decimal(nullable: false, precision: 5, scale: 2),
                        UpdatedAt = c.DateTime(nullable: false),
                    })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.ExamAttempts", t => t.AttemptId, cascadeDelete: true)
                .ForeignKey("dbo.Questions", t => t.QuestionId)
                .Index(t => new { t.AttemptId, t.QuestionId }, unique: true);
            
            CreateTable(
                "dbo.ExamAttempts",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        ExamId = c.Int(nullable: false),
                        StudentId = c.Int(nullable: false),
                        AttemptNumber = c.Int(nullable: false),
                        StartTime = c.DateTime(nullable: false),
                        ExpiresAt = c.DateTime(nullable: false),
                        SubmitTime = c.DateTime(),
                        TotalScore = c.Decimal(nullable: false, precision: 5, scale: 2),
                        Status = c.Int(nullable: false),
                    })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Exams", t => t.ExamId)
                .ForeignKey("dbo.Users", t => t.StudentId)
                .Index(t => new { t.ExamId, t.StudentId });
            
            CreateTable(
                "dbo.Exams",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        Grade = c.Int(nullable: false),
                        Title = c.String(nullable: false, maxLength: 300),
                        Description = c.String(maxLength: 1000),
                        DurationMinutes = c.Int(nullable: false),
                        MaxAttempts = c.Int(nullable: false),
                        ShuffleQuestions = c.Boolean(nullable: false),
                        ShuffleOptions = c.Boolean(nullable: false),
                        IsPublished = c.Boolean(nullable: false),
                        CreatedByUserId = c.Int(nullable: false),
                        CreatedAt = c.DateTime(nullable: false),
                    })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Users", t => t.CreatedByUserId)
                .Index(t => new { t.Grade, t.IsPublished })
                .Index(t => t.CreatedByUserId);
            
            CreateTable(
                "dbo.ExamQuestions",
                c => new
                    {
                        ExamId = c.Int(nullable: false),
                        QuestionId = c.Int(nullable: false),
                        Score = c.Decimal(nullable: false, precision: 5, scale: 2),
                        OrderIndex = c.Int(nullable: false),
                    })
                .PrimaryKey(t => new { t.ExamId, t.QuestionId })
                .ForeignKey("dbo.Exams", t => t.ExamId, cascadeDelete: true)
                .ForeignKey("dbo.Questions", t => t.QuestionId)
                .Index(t => t.ExamId)
                .Index(t => t.QuestionId);
            
            CreateTable(
                "dbo.Questions",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        Grade = c.Int(nullable: false),
                        QuestionType = c.Int(nullable: false),
                        Difficulty = c.Int(nullable: false),
                        ScoringRule = c.Int(nullable: false),
                        ContentHtml = c.String(nullable: false),
                        OptionsJson = c.String(nullable: false),
                        AnswerKeyJson = c.String(nullable: false),
                        ExplanationHtml = c.String(),
                        IsActive = c.Boolean(nullable: false),
                        CreatedByUserId = c.Int(nullable: false),
                        CreatedAt = c.DateTime(nullable: false),
                        UpdatedAt = c.DateTime(),
                    })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Users", t => t.CreatedByUserId)
                .Index(t => new { t.Grade, t.QuestionType, t.IsActive })
                .Index(t => t.CreatedByUserId);
            
            CreateTable(
                "dbo.Lessons",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        Grade = c.Int(nullable: false),
                        Title = c.String(nullable: false, maxLength: 300),
                        Summary = c.String(maxLength: 1000),
                        ContentHtml = c.String(nullable: false),
                        OrderIndex = c.Int(nullable: false),
                        IsPublished = c.Boolean(nullable: false),
                        CreatedByUserId = c.Int(nullable: false),
                        CreatedAt = c.DateTime(nullable: false),
                        UpdatedAt = c.DateTime(),
                    })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Users", t => t.CreatedByUserId)
                .Index(t => t.Grade)
                .Index(t => t.CreatedByUserId);
            
            CreateTable(
                "dbo.StudentLessons",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        LessonId = c.Int(nullable: false),
                        StudentId = c.Int(nullable: false),
                        Status = c.Int(nullable: false),
                        StartedAt = c.DateTime(nullable: false),
                        LastAccessedAt = c.DateTime(nullable: false),
                        CompletedAt = c.DateTime(),
                    })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Lessons", t => t.LessonId, cascadeDelete: true)
                .ForeignKey("dbo.Users", t => t.StudentId)
                .Index(t => new { t.LessonId, t.StudentId }, unique: true);
            
            CreateTable(
                "dbo.PracticeTopics",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        Grade = c.Int(nullable: false),
                        Title = c.String(nullable: false, maxLength: 300),
                        InstructionsHtml = c.String(),
                        AppType = c.Int(nullable: false),
                        TemplateFileId = c.String(maxLength: 128, unicode: false),
                        DefaultDurationMinutes = c.Int(nullable: false),
                        IsPublished = c.Boolean(nullable: false),
                        CreatedByUserId = c.Int(nullable: false),
                        CreatedAt = c.DateTime(nullable: false),
                    })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Users", t => t.CreatedByUserId)
                .Index(t => t.Grade)
                .Index(t => t.CreatedByUserId);
            
            CreateTable(
                "dbo.StudentPractices",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        TopicId = c.Int(),
                        StudentId = c.Int(nullable: false),
                        PracticeTitle = c.String(nullable: false, maxLength: 300),
                        AppType = c.Int(nullable: false),
                        CloudFileId = c.String(nullable: false, maxLength: 128, unicode: false),
                        FileUrl = c.String(nullable: false, maxLength: 500),
                        EmbedUrl = c.String(nullable: false, maxLength: 500),
                        AccessMode = c.Int(nullable: false),
                        PermissionId = c.String(maxLength: 64, unicode: false),
                        EditExpiresAt = c.DateTime(),
                        Status = c.Int(nullable: false),
                        TeacherComment = c.String(maxLength: 1000),
                        CreatedAt = c.DateTime(nullable: false),
                        ClosedOrSubmittedAt = c.DateTime(),
                    })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Users", t => t.StudentId)
                .ForeignKey("dbo.PracticeTopics", t => t.TopicId)
                .Index(t => t.TopicId)
                .Index(t => new { t.StudentId, t.Status })
                .Index(t => t.CloudFileId);
            
        }
        
        public override void Down()
        {
            DropForeignKey("dbo.StudentPractices", "TopicId", "dbo.PracticeTopics");
            DropForeignKey("dbo.StudentPractices", "StudentId", "dbo.Users");
            DropForeignKey("dbo.PracticeTopics", "CreatedByUserId", "dbo.Users");
            DropForeignKey("dbo.StudentLessons", "StudentId", "dbo.Users");
            DropForeignKey("dbo.StudentLessons", "LessonId", "dbo.Lessons");
            DropForeignKey("dbo.Lessons", "CreatedByUserId", "dbo.Users");
            DropForeignKey("dbo.ExamAttemptAnswers", "QuestionId", "dbo.Questions");
            DropForeignKey("dbo.ExamAttemptAnswers", "AttemptId", "dbo.ExamAttempts");
            DropForeignKey("dbo.ExamAttempts", "StudentId", "dbo.Users");
            DropForeignKey("dbo.ExamAttempts", "ExamId", "dbo.Exams");
            DropForeignKey("dbo.ExamQuestions", "QuestionId", "dbo.Questions");
            DropForeignKey("dbo.Questions", "CreatedByUserId", "dbo.Users");
            DropForeignKey("dbo.ExamQuestions", "ExamId", "dbo.Exams");
            DropForeignKey("dbo.Exams", "CreatedByUserId", "dbo.Users");
            DropForeignKey("dbo.Classes", "SchoolId", "dbo.Schools");
            DropForeignKey("dbo.UserLogins", "UserId", "dbo.Users");
            DropForeignKey("dbo.Users", "ClassId", "dbo.Classes");
            DropForeignKey("dbo.Users", "SchoolId", "dbo.Schools");
            DropIndex("dbo.StudentPractices", new[] { "CloudFileId" });
            DropIndex("dbo.StudentPractices", new[] { "StudentId", "Status" });
            DropIndex("dbo.StudentPractices", new[] { "TopicId" });
            DropIndex("dbo.PracticeTopics", new[] { "CreatedByUserId" });
            DropIndex("dbo.PracticeTopics", new[] { "Grade" });
            DropIndex("dbo.StudentLessons", new[] { "LessonId", "StudentId" });
            DropIndex("dbo.Lessons", new[] { "CreatedByUserId" });
            DropIndex("dbo.Lessons", new[] { "Grade" });
            DropIndex("dbo.Questions", new[] { "CreatedByUserId" });
            DropIndex("dbo.Questions", new[] { "Grade", "QuestionType", "IsActive" });
            DropIndex("dbo.ExamQuestions", new[] { "QuestionId" });
            DropIndex("dbo.ExamQuestions", new[] { "ExamId" });
            DropIndex("dbo.Exams", new[] { "CreatedByUserId" });
            DropIndex("dbo.Exams", new[] { "Grade", "IsPublished" });
            DropIndex("dbo.ExamAttempts", new[] { "ExamId", "StudentId" });
            DropIndex("dbo.ExamAttemptAnswers", new[] { "AttemptId", "QuestionId" });
            DropIndex("dbo.UserLogins", new[] { "Provider", "ProviderKey" });
            DropIndex("dbo.UserLogins", new[] { "UserId" });
            DropIndex("dbo.Users", new[] { "ClassId" });
            DropIndex("dbo.Users", new[] { "SchoolId" });
            DropIndex("dbo.Users", new[] { "Email" });
            DropIndex("dbo.Users", new[] { "Username" });
            DropIndex("dbo.Schools", new[] { "SchoolCode" });
            DropIndex("dbo.Classes", new[] { "SchoolId" });
            DropTable("dbo.StudentPractices");
            DropTable("dbo.PracticeTopics");
            DropTable("dbo.StudentLessons");
            DropTable("dbo.Lessons");
            DropTable("dbo.Questions");
            DropTable("dbo.ExamQuestions");
            DropTable("dbo.Exams");
            DropTable("dbo.ExamAttempts");
            DropTable("dbo.ExamAttemptAnswers");
            DropTable("dbo.UserLogins");
            DropTable("dbo.Users");
            DropTable("dbo.Schools");
            DropTable("dbo.Classes");
        }
    }
}
