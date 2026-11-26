namespace itexam_v2.Migrations
{
    using System;
    using System.Data.Entity.Migrations;

    public partial class AddQuestionIssueReports : DbMigration
    {
        public override void Up()
        {
            CreateTable(
                "dbo.QuestionIssueReports",
                c => new
                {
                    Id = c.Int(nullable: false, identity: true),
                    QuestionId = c.Int(nullable: false),
                    ExamId = c.Int(),
                    AttemptId = c.Int(),
                    SchoolId = c.Int(nullable: false),
                    ReporterStudentId = c.Int(nullable: false),
                    IssueType = c.Int(nullable: false),
                    Description = c.String(nullable: false, maxLength: 1000),
                    Status = c.Int(nullable: false),
                    ReportedDuringExam = c.Boolean(nullable: false),
                    TeacherNote = c.String(maxLength: 1000),
                    ResolvedByTeacherId = c.Int(),
                    CreatedAtUtc = c.DateTime(nullable: false, precision: 7, storeType: "datetime2"),
                    ResolvedAtUtc = c.DateTime(precision: 7, storeType: "datetime2"),
                })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.ExamAttempts", t => t.AttemptId)
                .ForeignKey("dbo.Exams", t => t.ExamId)
                .ForeignKey("dbo.Questions", t => t.QuestionId)
                .ForeignKey("dbo.Users", t => t.ReporterStudentId)
                .ForeignKey("dbo.Users", t => t.ResolvedByTeacherId)
                .Index(t => t.QuestionId)
                .Index(t => t.ExamId)
                .Index(t => t.AttemptId)
                .Index(t => t.ResolvedByTeacherId)
                .Index(t => new { t.SchoolId, t.Status, t.CreatedAtUtc })
                .Index(t => new { t.ReporterStudentId, t.QuestionId, t.Status });
        }

        public override void Down()
        {
            DropForeignKey("dbo.QuestionIssueReports", "ResolvedByTeacherId", "dbo.Users");
            DropForeignKey("dbo.QuestionIssueReports", "ReporterStudentId", "dbo.Users");
            DropForeignKey("dbo.QuestionIssueReports", "QuestionId", "dbo.Questions");
            DropForeignKey("dbo.QuestionIssueReports", "ExamId", "dbo.Exams");
            DropForeignKey("dbo.QuestionIssueReports", "AttemptId", "dbo.ExamAttempts");
            DropIndex("dbo.QuestionIssueReports", new[] { "ReporterStudentId", "QuestionId", "Status" });
            DropIndex("dbo.QuestionIssueReports", new[] { "SchoolId", "Status", "CreatedAtUtc" });
            DropIndex("dbo.QuestionIssueReports", new[] { "ResolvedByTeacherId" });
            DropIndex("dbo.QuestionIssueReports", new[] { "AttemptId" });
            DropIndex("dbo.QuestionIssueReports", new[] { "ExamId" });
            DropIndex("dbo.QuestionIssueReports", new[] { "QuestionId" });
            DropTable("dbo.QuestionIssueReports");
        }
    }
}
