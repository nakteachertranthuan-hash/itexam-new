namespace itexam_v2.Migrations
{
    using System;
    using System.Data.Entity.Migrations;

    public partial class AddPasswordResetTokens : DbMigration
    {
        public override void Up()
        {
            CreateTable(
                "dbo.PasswordResetTokens",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        UserId = c.Int(nullable: false),
                        VerifiedEmail = c.String(nullable: false, maxLength: 255),
                        CodeHash = c.String(nullable: false, maxLength: 128, unicode: false),
                        ResetSessionTokenHash = c.String(maxLength: 128, unicode: false),
                        FailedAttempts = c.Int(nullable: false),
                        CreatedAtUtc = c.DateTime(nullable: false),
                        ExpiresAtUtc = c.DateTime(nullable: false),
                        VerifiedAtUtc = c.DateTime(),
                        ResetSessionExpiresAtUtc = c.DateTime(),
                        UsedAtUtc = c.DateTime(),
                        IsRevoked = c.Boolean(nullable: false),
                    })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Users", t => t.UserId, cascadeDelete: true)
                .Index(t => new { t.UserId, t.IsRevoked, t.UsedAtUtc })
                .Index(t => t.ResetSessionTokenHash);
        }

        public override void Down()
        {
            DropForeignKey("dbo.PasswordResetTokens", "UserId", "dbo.Users");
            DropIndex("dbo.PasswordResetTokens", new[] { "ResetSessionTokenHash" });
            DropIndex("dbo.PasswordResetTokens", new[] { "UserId", "IsRevoked", "UsedAtUtc" });
            DropTable("dbo.PasswordResetTokens");
        }
    }
}
