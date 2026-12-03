namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddExamAttemptQuestionSnapshot : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.ExamAttemptAnswers", "QuestionTypeAtStart", c => c.Int());
            AddColumn("dbo.ExamAttemptAnswers", "ScoringRuleAtStart", c => c.Int());
            AddColumn("dbo.ExamAttemptAnswers", "ContentHtmlAtStart", c => c.String());
            AddColumn("dbo.ExamAttemptAnswers", "OptionsJsonAtStart", c => c.String());
            AddColumn("dbo.ExamAttemptAnswers", "AnswerKeyJsonAtStart", c => c.String());
            AddColumn("dbo.ExamAttemptAnswers", "ExplanationHtmlAtStart", c => c.String());
            // Pin existing attempts to the question version current at deploy so later edits stop changing them.
            Sql(@"UPDATE a SET
                    a.QuestionTypeAtStart = q.QuestionType,
                    a.ScoringRuleAtStart = q.ScoringRule,
                    a.ContentHtmlAtStart = q.ContentHtml,
                    a.OptionsJsonAtStart = q.OptionsJson,
                    a.AnswerKeyJsonAtStart = q.AnswerKeyJson,
                    a.ExplanationHtmlAtStart = q.ExplanationHtml
                  FROM dbo.ExamAttemptAnswers a
                  INNER JOIN dbo.Questions q ON q.Id = a.QuestionId");
        }

        public override void Down()
        {
            DropColumn("dbo.ExamAttemptAnswers", "ExplanationHtmlAtStart");
            DropColumn("dbo.ExamAttemptAnswers", "AnswerKeyJsonAtStart");
            DropColumn("dbo.ExamAttemptAnswers", "OptionsJsonAtStart");
            DropColumn("dbo.ExamAttemptAnswers", "ContentHtmlAtStart");
            DropColumn("dbo.ExamAttemptAnswers", "ScoringRuleAtStart");
            DropColumn("dbo.ExamAttemptAnswers", "QuestionTypeAtStart");
        }
    }
}
