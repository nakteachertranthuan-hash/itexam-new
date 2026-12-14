using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    public partial class AddInteractiveHtmlLessons : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.Lessons", "ContentType", c => c.Int(nullable: false));
            CreateTable(
                "dbo.LessonInteractivePackages",
                c => new
                {
                    Id = c.Int(nullable: false, identity: true),
                    LessonId = c.Int(nullable: false),
                    Version = c.Int(nullable: false),
                    Html = c.String(nullable: false),
                    Sha256 = c.String(nullable: false, maxLength: 64, fixedLength: true, unicode: false),
                    SizeBytes = c.Int(nullable: false),
                    UploadedByUserId = c.Int(nullable: false),
                    UploadedAtUtc = c.DateTime(nullable: false)
                })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Lessons", t => t.LessonId, cascadeDelete: true)
                .Index(t => new { t.LessonId, t.Version }, unique: true);

            CreateTable(
                "dbo.LessonInteractiveCheckpoints",
                c => new
                {
                    Id = c.Int(nullable: false, identity: true),
                    PackageId = c.Int(nullable: false),
                    Key = c.String(nullable: false, maxLength: 64, unicode: false),
                    Prompt = c.String(nullable: false, maxLength: 500),
                    AnswerJson = c.String(nullable: false, maxLength: 2000),
                    OrderIndex = c.Int(nullable: false)
                })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.LessonInteractivePackages", t => t.PackageId, cascadeDelete: true)
                .Index(t => new { t.PackageId, t.Key }, unique: true);
        }

        public override void Down()
        {
            DropForeignKey("dbo.LessonInteractiveCheckpoints", "PackageId", "dbo.LessonInteractivePackages");
            DropForeignKey("dbo.LessonInteractivePackages", "LessonId", "dbo.Lessons");
            DropIndex("dbo.LessonInteractiveCheckpoints", new[] { "PackageId", "Key" });
            DropIndex("dbo.LessonInteractivePackages", new[] { "LessonId", "Version" });
            DropTable("dbo.LessonInteractiveCheckpoints");
            DropTable("dbo.LessonInteractivePackages");
            DropColumn("dbo.Lessons", "ContentType");
        }
    }
}
