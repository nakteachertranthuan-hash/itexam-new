namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddExamAttemptTeacherGrade : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.ExamAttempts", "TeacherGradedAt", c => c.DateTime());
            AddColumn("dbo.ExamAttempts", "TeacherGradedByUserId", c => c.Int());
            AddColumn("dbo.ExamAttempts", "TeacherFeedback", c => c.String(maxLength: 1000));
        }

        public override void Down()
        {
            DropColumn("dbo.ExamAttempts", "TeacherFeedback");
            DropColumn("dbo.ExamAttempts", "TeacherGradedByUserId");
            DropColumn("dbo.ExamAttempts", "TeacherGradedAt");
        }
    }
}
