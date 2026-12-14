using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    public partial class AddVideoLessons : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.LessonInteractiveCheckpoints", "VideoTimeSeconds", c => c.Int());
            AddColumn("dbo.LessonInteractiveCheckpoints", "VideoOptionsJson", c => c.String(maxLength: 2000));
            AddColumn("dbo.LessonInteractivePackages", "YouTubeVideoId", c => c.String(maxLength: 11, unicode: false));
            AddColumn("dbo.StudentLessons", "VideoEndedVersion", c => c.Int());
        }

        public override void Down()
        {
            DropColumn("dbo.StudentLessons", "VideoEndedVersion");
            DropColumn("dbo.LessonInteractivePackages", "YouTubeVideoId");
            DropColumn("dbo.LessonInteractiveCheckpoints", "VideoOptionsJson");
            DropColumn("dbo.LessonInteractiveCheckpoints", "VideoTimeSeconds");
        }
    }
}
