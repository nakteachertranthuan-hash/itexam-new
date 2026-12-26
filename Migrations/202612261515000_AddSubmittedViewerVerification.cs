using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    public partial class AddSubmittedViewerVerification : DbMigration
    {
        public override void Up()
        {
            // Historical publication state is unknown; do not infer it from captured evidence.
            AddColumn("dbo.ExamPracticeArtifacts", "SubmittedViewerVerifiedAtUtc", c => c.DateTime(precision: 7, storeType: "datetime2"));
            AddColumn("dbo.ExamPracticeArtifacts", "SubmittedViewerError", c => c.String(maxLength: 500));
            AddColumn("dbo.ExamPracticeCaptureJobs", "PublicationAttempts", c => c.Int(nullable: false, defaultValue: 0));
            AddColumn("dbo.ExamPracticeCaptureJobs", "PublicationOnly", c => c.Boolean(nullable: false, defaultValue: false));
        }

        public override void Down()
        {
            DropColumn("dbo.ExamPracticeCaptureJobs", "PublicationOnly");
            DropColumn("dbo.ExamPracticeCaptureJobs", "PublicationAttempts");
            DropColumn("dbo.ExamPracticeArtifacts", "SubmittedViewerError");
            DropColumn("dbo.ExamPracticeArtifacts", "SubmittedViewerVerifiedAtUtc");
        }
    }
}
