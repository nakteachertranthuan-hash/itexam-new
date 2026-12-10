using System.Data.Entity.Migrations;
using itexam_v2.Models.Entities;

namespace itexam_v2.Migrations
{
    public partial class AddClassMaxStudents : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.Classes", "MaxStudents", c => c.Int(nullable: false, defaultValue: SchoolClass.DefaultMaxStudents));
            Sql("ALTER TABLE dbo.Classes ADD CONSTRAINT CK_Classes_MaxStudents CHECK (MaxStudents >= 1)");
        }

        public override void Down()
        {
            Sql("ALTER TABLE dbo.Classes DROP CONSTRAINT CK_Classes_MaxStudents");
            DropColumn("dbo.Classes", "MaxStudents");
        }
    }
}
