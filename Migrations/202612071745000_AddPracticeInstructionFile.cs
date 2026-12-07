namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddPracticeInstructionFile : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.PracticeTopics", "InstructionFileId", c => c.String(maxLength: 128, unicode: false));
            AddColumn("dbo.PracticeTopics", "InstructionFileName", c => c.String(maxLength: 200));
        }

        public override void Down()
        {
            DropColumn("dbo.PracticeTopics", "InstructionFileName");
            DropColumn("dbo.PracticeTopics", "InstructionFileId");
        }
    }
}
