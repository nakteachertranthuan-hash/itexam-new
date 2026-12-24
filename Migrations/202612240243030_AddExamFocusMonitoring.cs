using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    public partial class AddExamFocusMonitoring : DbMigration
    {
        public override void Up()
        {
            CreateTable(
                "dbo.ExamFocusEvents",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        ExamAttemptId = c.Int(nullable: false),
                        ClientEventId = c.String(nullable: false, maxLength: 64),
                        EventType = c.String(nullable: false, maxLength: 32),
                        OccurredAtUtc = c.DateTime(nullable: false, precision: 7, storeType: "datetime2"),
                        DurationSeconds = c.Int(),
                        Note = c.String(maxLength: 250),
                    })
                .PrimaryKey(t => t.Id)
                .Index(t => new { t.ExamAttemptId, t.ClientEventId }, unique: true);

            AddColumn("dbo.ExamAttempts", "FocusMonitoringEnabled", c => c.Boolean(nullable: false));
            AddColumn("dbo.Exams", "EnableFocusMonitoring", c => c.Boolean(nullable: false));
            AddForeignKey("dbo.ExamFocusEvents", "ExamAttemptId", "dbo.ExamAttempts", "Id", cascadeDelete: true);
        }

        public override void Down()
        {
            DropForeignKey("dbo.ExamFocusEvents", "ExamAttemptId", "dbo.ExamAttempts");
            DropIndex("dbo.ExamFocusEvents", new[] { "ExamAttemptId", "ClientEventId" });
            DropColumn("dbo.Exams", "EnableFocusMonitoring");
            DropColumn("dbo.ExamAttempts", "FocusMonitoringEnabled");
            DropTable("dbo.ExamFocusEvents");
        }
    }
}
