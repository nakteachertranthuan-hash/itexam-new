namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddStudentPracticeImages : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.StudentPractices", "WorkspaceOpenId", c => c.Guid());
            CreateTable(
                "dbo.StudentPracticeImages",
                c => new
                {
                    PracticeId = c.Int(nullable: false),
                    Content = c.Binary(nullable: false),
                    ContentType = c.String(nullable: false, maxLength: 100),
                    UploadedAt = c.DateTime(nullable: false)
                })
                .PrimaryKey(t => t.PracticeId)
                .ForeignKey("dbo.StudentPractices", t => t.PracticeId, cascadeDelete: true)
                .Index(t => t.PracticeId);
        }

        public override void Down()
        {
            DropForeignKey("dbo.StudentPracticeImages", "PracticeId", "dbo.StudentPractices");
            DropIndex("dbo.StudentPracticeImages", new[] { "PracticeId" });
            DropTable("dbo.StudentPracticeImages");
            DropColumn("dbo.StudentPractices", "WorkspaceOpenId");
        }
    }
}
