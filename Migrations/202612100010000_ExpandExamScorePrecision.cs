namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class ExpandExamScorePrecision : DbMigration
    {
        public override void Up()
        {
            AlterColumn("dbo.ExamQuestions", "Score", c => c.Decimal(nullable: false, precision: 6, scale: 3));
            AlterColumn("dbo.ExamAttemptAnswers", "EarnedScore", c => c.Decimal(nullable: false, precision: 6, scale: 3));
            AlterColumn("dbo.ExamAttemptAnswers", "MaxScoreAtStart", c => c.Decimal(precision: 6, scale: 3));
            AlterColumn("dbo.ExamAttempts", "TotalScore", c => c.Decimal(nullable: false, precision: 6, scale: 3));
        }

        public override void Down()
        {
            Sql(@"IF EXISTS (SELECT 1 FROM dbo.ExamQuestions WHERE Score % 0.01 <> 0)
                OR EXISTS (SELECT 1 FROM dbo.ExamAttemptAnswers WHERE EarnedScore % 0.01 <> 0 OR MaxScoreAtStart % 0.01 <> 0)
                OR EXISTS (SELECT 1 FROM dbo.ExamAttempts WHERE TotalScore % 0.01 <> 0)
                THROW 50001, 'Cannot downgrade exam score precision without losing data.', 1;");
            AlterColumn("dbo.ExamQuestions", "Score", c => c.Decimal(nullable: false, precision: 5, scale: 2));
            AlterColumn("dbo.ExamAttemptAnswers", "EarnedScore", c => c.Decimal(nullable: false, precision: 5, scale: 2));
            AlterColumn("dbo.ExamAttemptAnswers", "MaxScoreAtStart", c => c.Decimal(precision: 5, scale: 2));
            AlterColumn("dbo.ExamAttempts", "TotalScore", c => c.Decimal(nullable: false, precision: 5, scale: 2));
        }
    }
}
