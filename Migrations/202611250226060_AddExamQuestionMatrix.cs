namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddExamQuestionMatrix : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.Exams", "QuestionMatrixJson", c => c.String(maxLength: 500));
        }

        public override void Down()
        {
            DropColumn("dbo.Exams", "QuestionMatrixJson");
        }
    }
}
