namespace itexam_v2.Migrations
{
    using System;
    using System.Data.Entity.Migrations;

    public partial class AddPracticeDriveQueue : DbMigration
    {
        public override void Up()
        {
            CreateTable(
                "dbo.PracticeDriveJobs",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        Kind = c.Int(nullable: false),
                        TargetId = c.Int(nullable: false),
                        TemplateFileId = c.String(maxLength: 128, unicode: false),
                        FileName = c.String(maxLength: 300),
                        StudentEmail = c.String(maxLength: 256),
                        ReservedFileId = c.String(maxLength: 128, unicode: false),
                        Attempts = c.Int(nullable: false),
                        AvailableAtUtc = c.DateTime(precision: 7, storeType: "datetime2"),
                        LeaseUntilUtc = c.DateTime(precision: 7, storeType: "datetime2"),
                        LeaseToken = c.Guid(),
                        FailedAtUtc = c.DateTime(precision: 7, storeType: "datetime2"),
                        LastError = c.String(maxLength: 500),
                        CreatedAtUtc = c.DateTime(nullable: false, precision: 7, storeType: "datetime2"),
                    })
                .PrimaryKey(t => t.Id)
                .Index(t => new { t.Kind, t.TargetId }, unique: true)
                .Index(t => new { t.AvailableAtUtc, t.LeaseUntilUtc });

        }

        public override void Down()
        {
            DropIndex("dbo.PracticeDriveJobs", new[] { "AvailableAtUtc", "LeaseUntilUtc" });
            DropIndex("dbo.PracticeDriveJobs", new[] { "Kind", "TargetId" });
            DropTable("dbo.PracticeDriveJobs");
        }
    }
}
