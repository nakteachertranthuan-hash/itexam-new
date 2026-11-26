namespace itexam_v2.Migrations
{
    using System;
    using System.Data.Entity.Migrations;

    public partial class AddStudentWrongQuestionProgress : DbMigration
    {
        public override void Up()
        {
            CreateTable(
                "dbo.StudentWrongQuestionProgresses",
                c => new
                {
                    Id = c.Int(nullable: false, identity: true),
                    StudentId = c.Int(nullable: false),
                    QuestionId = c.Int(nullable: false),
                    PracticeAttempts = c.Int(nullable: false),
                    CorrectPracticeCount = c.Int(nullable: false),
                    IsMastered = c.Boolean(nullable: false),
                    LastWrongAtUtc = c.DateTime(nullable: false, precision: 7, storeType: "datetime2"),
                    LastPracticedAtUtc = c.DateTime(precision: 7, storeType: "datetime2"),
                })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Questions", t => t.QuestionId)
                .ForeignKey("dbo.Users", t => t.StudentId)
                .Index(t => new { t.StudentId, t.QuestionId }, unique: true)
                .Index(t => new { t.StudentId, t.IsMastered })
                .Index(t => t.QuestionId);
        }

        public override void Down()
        {
            DropForeignKey("dbo.StudentWrongQuestionProgresses", "StudentId", "dbo.Users");
            DropForeignKey("dbo.StudentWrongQuestionProgresses", "QuestionId", "dbo.Questions");
            DropIndex("dbo.StudentWrongQuestionProgresses", new[] { "QuestionId" });
            DropIndex("dbo.StudentWrongQuestionProgresses", new[] { "StudentId", "IsMastered" });
            DropIndex("dbo.StudentWrongQuestionProgresses", new[] { "StudentId", "QuestionId" });
            DropTable("dbo.StudentWrongQuestionProgresses");
        }
    }
}
