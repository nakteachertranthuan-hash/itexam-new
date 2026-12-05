namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddExamPracticeVerification : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.ExamPracticeArtifacts", "DriveVerifiedAtUtc", c => c.DateTime());
            AddColumn("dbo.ExamPracticeArtifacts", "DriveVerifiedModifiedUtc", c => c.DateTime());
            AddColumn("dbo.ExamPracticeArtifacts", "DriveVerifiedRevisionId", c => c.String(maxLength: 200));
        }

        public override void Down()
        {
            DropColumn("dbo.ExamPracticeArtifacts", "DriveVerifiedRevisionId");
            DropColumn("dbo.ExamPracticeArtifacts", "DriveVerifiedModifiedUtc");
            DropColumn("dbo.ExamPracticeArtifacts", "DriveVerifiedAtUtc");
        }
    }
}
