namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddExamPracticeDriveLock : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.ExamPracticeArtifacts", "DriveLockedAt", c => c.DateTime());
            AddColumn("dbo.ExamPracticeArtifacts", "DriveVerificationCutoff", c => c.DateTime());
        }

        public override void Down()
        {
            DropColumn("dbo.ExamPracticeArtifacts", "DriveVerificationCutoff");
            DropColumn("dbo.ExamPracticeArtifacts", "DriveLockedAt");
        }
    }
}
