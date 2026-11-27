namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddStudentPracticeWorkspaceOpenId : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.StudentPractices", "WorkspaceOpenId", c => c.Guid());
        }

        public override void Down()
        {
            DropColumn("dbo.StudentPractices", "WorkspaceOpenId");
        }
    }
}
