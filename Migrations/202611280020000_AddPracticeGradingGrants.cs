namespace itexam_v2.Migrations
{
    using System;
    using System.Data.Entity.Migrations;

    public partial class AddPracticeGradingGrants : DbMigration
    {
        public override void Up()
        {
            CreateTable(
                "dbo.PracticeGradingGrants",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        TeacherUserId = c.Int(nullable: false),
                        TeacherGoogleEmail = c.String(nullable: false, maxLength: 256),
                        CloudFileId = c.String(nullable: false, maxLength: 200, unicode: false),
                        DrivePermissionId = c.String(nullable: false, maxLength: 200, unicode: false),
                        ExamAttemptId = c.Int(),
                        ExamQuestionId = c.Int(),
                        StudentPracticeId = c.Int(),
                        SchoolId = c.Int(nullable: false),
                        StudentId = c.Int(nullable: false),
                        ClassId = c.Int(),
                        SubjectId = c.Int(nullable: false),
                        GrantedAtUtc = c.DateTime(nullable: false, precision: 7, storeType: "datetime2"),
                        ExpiresAtUtc = c.DateTime(nullable: false, precision: 7, storeType: "datetime2"),
                        RevocationRequestedAtUtc = c.DateTime(precision: 7, storeType: "datetime2"),
                        RevokedAtUtc = c.DateTime(precision: 7, storeType: "datetime2"),
                        RevocationReason = c.String(maxLength: 200),
                    })
                .PrimaryKey(t => t.Id)
                .Index(t => new { t.TeacherUserId, t.RevokedAtUtc })
                .Index(t => new { t.StudentId, t.RevokedAtUtc })
                .Index(t => new { t.CloudFileId, t.TeacherUserId, t.RevokedAtUtc });
        }

        public override void Down()
        {
            DropIndex("dbo.PracticeGradingGrants", new[] { "CloudFileId", "TeacherUserId", "RevokedAtUtc" });
            DropIndex("dbo.PracticeGradingGrants", new[] { "StudentId", "RevokedAtUtc" });
            DropIndex("dbo.PracticeGradingGrants", new[] { "TeacherUserId", "RevokedAtUtc" });
            DropTable("dbo.PracticeGradingGrants");
        }
    }
}
