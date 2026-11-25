namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddUserActivationCode : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.Users", "ActivationCodeHash", c => c.String(maxLength: 200, unicode: false));
        }

        public override void Down()
        {
            Sql("UPDATE dbo.Users SET IsActive = 0 WHERE ActivationCodeHash IS NOT NULL");
            DropColumn("dbo.Users", "ActivationCodeHash");
        }
    }
}
