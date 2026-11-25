namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddAttemptAnswerMaxScore : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.ExamAttemptAnswers", "MaxScoreAtStart", c => c.Decimal(precision: 5, scale: 2));
            Sql(@"UPDATE answer
SET MaxScoreAtStart = CASE WHEN pick.Score > answer.EarnedScore THEN pick.Score ELSE answer.EarnedScore END
FROM dbo.ExamAttemptAnswers AS answer
INNER JOIN dbo.ExamAttempts AS attempt ON attempt.Id = answer.AttemptId
INNER JOIN dbo.ExamQuestions AS pick ON pick.ExamId = attempt.ExamId AND pick.QuestionId = answer.QuestionId");
        }

        public override void Down()
        {
            DropColumn("dbo.ExamAttemptAnswers", "MaxScoreAtStart");
        }
    }
}
