namespace itexam_v2.Migrations
{
    using System;
    using System.Data.Entity.Migrations;
    
    public partial class AddExamAccessCode : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.Exams", "AccessCode", c => c.String(maxLength: 50));
        }
        
        public override void Down()
        {
            DropColumn("dbo.Exams", "AccessCode");
        }
    }
}
