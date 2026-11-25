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
            DropColumn("dbo.Users", "ActivationCodeHash");
        }
    }
}
