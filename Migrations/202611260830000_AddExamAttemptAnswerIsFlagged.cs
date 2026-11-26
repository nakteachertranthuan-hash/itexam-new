namespace itexam_v2.Migrations
{
    using System;
    using System.Data.Entity.Migrations;

    public partial class AddExamAttemptAnswerIsFlagged : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.ExamAttemptAnswers", "IsFlagged", c => c.Boolean(nullable: false, defaultValue: false));
        }

        public override void Down()
        {
            DropColumn("dbo.ExamAttemptAnswers", "IsFlagged");
        }
    }
}
