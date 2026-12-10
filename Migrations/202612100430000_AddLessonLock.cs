using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    public partial class AddLessonLock : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.Lessons", "IsLocked", c => c.Boolean(nullable: false, defaultValue: false));
        }

        public override void Down()
        {
            DropColumn("dbo.Lessons", "IsLocked");
        }
    }
}
