namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddLessonLearningPathAndQuiz : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.Lessons", "PracticeTopicId", c => c.Int());
            AddColumn("dbo.Lessons", "QuizQuestionsJson", c => c.String());
            AddColumn("dbo.Lessons", "QuizPassScore", c => c.Decimal(nullable: false, precision: 4, scale: 2, defaultValue: 6.5m));
            CreateIndex("dbo.Lessons", "PracticeTopicId");
            AddForeignKey("dbo.Lessons", "PracticeTopicId", "dbo.PracticeTopics", "Id");

            CreateTable(
                "dbo.StudentLessonQuizAttempts",
                c => new
                {
                    Id = c.Int(nullable: false, identity: true),
                    LessonId = c.Int(nullable: false),
                    StudentId = c.Int(nullable: false),
                    AttemptNumber = c.Int(nullable: false),
                    AnswersJson = c.String(),
                    CorrectCount = c.Int(nullable: false),
                    TotalQuestions = c.Int(nullable: false),
                    Score = c.Decimal(nullable: false, precision: 5, scale: 2),
                    IsPassed = c.Boolean(nullable: false),
                    SubmittedAt = c.DateTime(nullable: false)
                })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Lessons", t => t.LessonId, cascadeDelete: true)
                .ForeignKey("dbo.Users", t => t.StudentId)
                .Index(t => new { t.LessonId, t.StudentId })
                .Index(t => new { t.StudentId, t.SubmittedAt });
        }

        public override void Down()
        {
            DropForeignKey("dbo.StudentLessonQuizAttempts", "StudentId", "dbo.Users");
            DropForeignKey("dbo.StudentLessonQuizAttempts", "LessonId", "dbo.Lessons");
            DropIndex("dbo.StudentLessonQuizAttempts", new[] { "StudentId", "SubmittedAt" });
            DropIndex("dbo.StudentLessonQuizAttempts", new[] { "LessonId", "StudentId" });
            DropTable("dbo.StudentLessonQuizAttempts");

            DropForeignKey("dbo.Lessons", "PracticeTopicId", "dbo.PracticeTopics");
            DropIndex("dbo.Lessons", new[] { "PracticeTopicId" });
            DropColumn("dbo.Lessons", "QuizPassScore");
            DropColumn("dbo.Lessons", "QuizQuestionsJson");
            DropColumn("dbo.Lessons", "PracticeTopicId");
        }
    }
}
