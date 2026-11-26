namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddUserAvatarKey : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.Users", "AvatarKey", c => c.String(maxLength: 255, unicode: false));
        }

        public override void Down()
        {
            DropColumn("dbo.Users", "AvatarKey");
        }
    }
}
