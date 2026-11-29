namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddUserGoogleLinkPromptHandled : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.Users", "GoogleLinkPromptHandled", c => c.Boolean(nullable: false, defaultValue: false));
            // Mark already-active historical accounts as handled so established teachers are not retroactively prompted,
            // while keeping newly created accounts and unactivated imported accounts (ActivationCodeHash IS NOT NULL) eligible.
            Sql("UPDATE dbo.Users SET GoogleLinkPromptHandled = 1 WHERE ActivationCodeHash IS NULL");
        }

        public override void Down()
        {
            DropColumn("dbo.Users", "GoogleLinkPromptHandled");
        }
    }
}
