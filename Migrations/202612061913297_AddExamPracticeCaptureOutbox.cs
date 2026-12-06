namespace itexam_v2.Migrations
{
    using System;
    using System.Data.Entity.Migrations;

    public partial class AddExamPracticeCaptureOutbox : DbMigration
    {
        public override void Up()
        {
            CreateTable(
                "dbo.ExamPracticeCaptureJobs",
                c => new
                    {
                        ArtifactId = c.Int(nullable: false),
                        CaptureRequested = c.Boolean(nullable: false),
                        Attempts = c.Int(nullable: false),
                        AvailableAtUtc = c.DateTime(precision: 7, storeType: "datetime2"),
                        LeaseUntilUtc = c.DateTime(precision: 7, storeType: "datetime2"),
                        LeaseToken = c.Guid(),
                        FailedAtUtc = c.DateTime(precision: 7, storeType: "datetime2"),
                    })
                .PrimaryKey(t => t.ArtifactId)
                .ForeignKey("dbo.ExamPracticeArtifacts", t => t.ArtifactId, cascadeDelete: true)
                .Index(t => t.ArtifactId)
                .Index(t => new { t.AvailableAtUtc, t.LeaseUntilUtc });

        }

        public override void Down()
        {
            DropForeignKey("dbo.ExamPracticeCaptureJobs", "ArtifactId", "dbo.ExamPracticeArtifacts");
            DropIndex("dbo.ExamPracticeCaptureJobs", new[] { "AvailableAtUtc", "LeaseUntilUtc" });
            DropIndex("dbo.ExamPracticeCaptureJobs", new[] { "ArtifactId" });
            DropTable("dbo.ExamPracticeCaptureJobs");
        }
    }
}
