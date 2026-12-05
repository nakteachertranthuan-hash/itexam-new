namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddExamAttemptVoid : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.ExamAttempts", "VoidedAtUtc", c => c.DateTime());
            AddColumn("dbo.ExamAttempts", "VoidedByUserId", c => c.Int());
            AddColumn("dbo.ExamAttempts", "VoidReason", c => c.String(maxLength: 1000));
        }

        public override void Down()
        {
            DropColumn("dbo.ExamAttempts", "VoidReason");
            DropColumn("dbo.ExamAttempts", "VoidedByUserId");
            DropColumn("dbo.ExamAttempts", "VoidedAtUtc");
        }
    }
}
