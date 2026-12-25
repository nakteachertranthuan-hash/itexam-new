using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    public partial class AddExamResultPolicyAndAnswerRevision : DbMigration
    {
        public override void Up()
        {
            // New rows default to private. Existing exams retain their previous published-result behavior.
            AddColumn("dbo.Exams", "AllowStudentViewResult", c => c.Boolean(nullable: false, defaultValue: false));
            Sql("UPDATE dbo.Exams SET AllowStudentViewResult = 1;");
            AddColumn("dbo.ExamAttemptAnswers", "AnswerRevision", c => c.Long(nullable: false, defaultValue: 0L));
        }

        public override void Down()
        {
            DropColumn("dbo.ExamAttemptAnswers", "AnswerRevision");
            DropColumn("dbo.Exams", "AllowStudentViewResult");
        }
    }
}
