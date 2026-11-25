namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddExamPracticeArtifacts : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.ExamAttemptAnswers", "RequiresManualGrading", c => c.Boolean(nullable: false));
            AddColumn("dbo.ExamAttemptAnswers", "ManualGradedAt", c => c.DateTime());
            AddColumn("dbo.ExamAttemptAnswers", "ManualGradedByUserId", c => c.Int());
            AddColumn("dbo.ExamAttemptAnswers", "TeacherFeedback", c => c.String(maxLength: 2000));

            CreateTable(
                "dbo.ExamPracticeArtifacts",
                c => new
                {
                    Id = c.Int(nullable: false, identity: true),
                    AttemptId = c.Int(nullable: false),
                    QuestionId = c.Int(nullable: false),
                    SchoolId = c.Int(nullable: false),
                    StudentId = c.Int(nullable: false),
                    AppType = c.Int(nullable: false),
                    CloudFileId = c.String(maxLength: 200),
                    PermissionId = c.String(maxLength: 200),
                    EditUrl = c.String(maxLength: 1000),
                    Content = c.Binary(),
                    ContentType = c.String(maxLength: 100),
                    CapturedAt = c.DateTime(),
                    CaptureError = c.String(maxLength: 500),
                    CreatedAt = c.DateTime(nullable: false),
                    UpdatedAt = c.DateTime(nullable: false)
                })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.ExamAttempts", t => t.AttemptId, cascadeDelete: true)
                .ForeignKey("dbo.Questions", t => t.QuestionId)
                .Index(t => new { t.AttemptId, t.QuestionId }, unique: true)
                .Index(t => t.QuestionId)
                .Index(t => new { t.SchoolId, t.StudentId });
        }

        public override void Down()
        {
            DropForeignKey("dbo.ExamPracticeArtifacts", "QuestionId", "dbo.Questions");
            DropForeignKey("dbo.ExamPracticeArtifacts", "AttemptId", "dbo.ExamAttempts");
            DropIndex("dbo.ExamPracticeArtifacts", new[] { "SchoolId", "StudentId" });
            DropIndex("dbo.ExamPracticeArtifacts", new[] { "QuestionId" });
            DropIndex("dbo.ExamPracticeArtifacts", new[] { "AttemptId", "QuestionId" });
            DropTable("dbo.ExamPracticeArtifacts");
            DropColumn("dbo.ExamAttemptAnswers", "TeacherFeedback");
            DropColumn("dbo.ExamAttemptAnswers", "ManualGradedByUserId");
            DropColumn("dbo.ExamAttemptAnswers", "ManualGradedAt");
            DropColumn("dbo.ExamAttemptAnswers", "RequiresManualGrading");
        }
    }
}
