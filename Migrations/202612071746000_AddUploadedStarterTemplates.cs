namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddUploadedStarterTemplates : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.PracticeTopics", "UploadedTemplateName", c => c.String(maxLength: 200));
            AddColumn("dbo.Questions", "UploadedTemplateName", c => c.String(maxLength: 200));
        }

        public override void Down()
        {
            DropColumn("dbo.Questions", "UploadedTemplateName");
            DropColumn("dbo.PracticeTopics", "UploadedTemplateName");
        }
    }
}
