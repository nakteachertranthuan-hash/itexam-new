namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddStudentLessonCheckpoints : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.LessonInteractiveCheckpoints", "IgnoreAnswerOrder", c => c.Boolean(nullable: false));
            CreateTable(
                "dbo.StudentLessonCheckpoints",
                c => new
                {
                    CheckpointId = c.Int(nullable: false),
                    StudentId = c.Int(nullable: false),
                    CorrectAtUtc = c.DateTime(nullable: false)
                })
                .PrimaryKey(t => new { t.CheckpointId, t.StudentId })
                .ForeignKey("dbo.LessonInteractiveCheckpoints", t => t.CheckpointId, cascadeDelete: true)
                .ForeignKey("dbo.Users", t => t.StudentId)
                .Index(t => t.CheckpointId)
                .Index(t => t.StudentId);
        }

        public override void Down()
        {
            DropForeignKey("dbo.StudentLessonCheckpoints", "StudentId", "dbo.Users");
            DropForeignKey("dbo.StudentLessonCheckpoints", "CheckpointId", "dbo.LessonInteractiveCheckpoints");
            DropIndex("dbo.StudentLessonCheckpoints", new[] { "StudentId" });
            DropIndex("dbo.StudentLessonCheckpoints", new[] { "CheckpointId" });
            DropTable("dbo.StudentLessonCheckpoints");
            DropColumn("dbo.LessonInteractiveCheckpoints", "IgnoreAnswerOrder");
        }
    }
}
