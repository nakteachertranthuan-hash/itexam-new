namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddLoginDeviceTransfers : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.Users", "ActiveSessionLastActivityAt", c => c.DateTime());
            AddColumn("dbo.Users", "ActiveSessionStamp", c => c.String(maxLength: 64, unicode: false));
            AddColumn("dbo.Users", "LastSeenAt", c => c.DateTime());
            CreateTable(
                "dbo.LoginTransferRequests",
                c => new
                {
                    Id = c.Int(nullable: false, identity: true),
                    UserId = c.Int(nullable: false),
                    TokenHash = c.String(nullable: false, maxLength: 64, unicode: false),
                    ExpectedStamp = c.String(nullable: false, maxLength: 64, unicode: false),
                    Provider = c.Int(nullable: false),
                    GoogleSubject = c.String(maxLength: 128, unicode: false),
                    GoogleEmail = c.String(maxLength: 150),
                    CreatedAt = c.DateTime(nullable: false),
                    ExpiresAt = c.DateTime(nullable: false),
                    IpAddress = c.String(maxLength: 64),
                    UserAgent = c.String(maxLength: 512),
                    Status = c.Int(nullable: false),
                    DecidedAt = c.DateTime(),
                    DecidedByUserId = c.Int(),
                    NotifiedAt = c.DateTime(),
                    TeacherHelpRequestedAt = c.DateTime(),
                    TeacherHelpDeniedAt = c.DateTime(),
                    TeacherHelpDeniedByUserId = c.Int(),
                    CodeHash = c.String(maxLength: 64, unicode: false),
                    CodeEmail = c.String(maxLength: 150),
                    CodeSentAt = c.DateTime(),
                    CodeFailedAttempts = c.Int(nullable: false)
                })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Users", t => t.UserId, cascadeDelete: true)
                .Index(t => t.TokenHash, unique: true)
                .Index(t => new { t.UserId, t.Status, t.ExpiresAt });
        }

        public override void Down()
        {
            DropForeignKey("dbo.LoginTransferRequests", "UserId", "dbo.Users");
            DropIndex("dbo.LoginTransferRequests", new[] { "UserId", "Status", "ExpiresAt" });
            DropIndex("dbo.LoginTransferRequests", new[] { "TokenHash" });
            DropTable("dbo.LoginTransferRequests");
            DropColumn("dbo.Users", "LastSeenAt");
            DropColumn("dbo.Users", "ActiveSessionLastActivityAt");
            DropColumn("dbo.Users", "ActiveSessionStamp");
        }
    }
}
