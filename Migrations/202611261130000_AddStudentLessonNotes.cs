namespace itexam_v2.Migrations
{
    using System;
    using System.Data.Entity.Migrations;

    public partial class AddStudentLessonNotes : DbMigration
    {
        public override void Up()
        {
            CreateTable(
                "dbo.StudentLessonNotes",
                c => new
                {
                    Id = c.Int(nullable: false, identity: true),
                    StudentId = c.Int(nullable: false),
                    LessonId = c.Int(nullable: false),
                    Title = c.String(nullable: false, maxLength: 200),
                    Content = c.String(nullable: false, maxLength: 2000),
                    CreatedAtUtc = c.DateTime(nullable: false, precision: 7, storeType: "datetime2"),
                    UpdatedAtUtc = c.DateTime(nullable: false, precision: 7, storeType: "datetime2"),
                })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Lessons", t => t.LessonId, cascadeDelete: true)
                .ForeignKey("dbo.Users", t => t.StudentId)
                .Index(t => new { t.StudentId, t.LessonId, t.UpdatedAtUtc })
                .Index(t => new { t.StudentId, t.UpdatedAtUtc });
        }

        public override void Down()
        {
            DropForeignKey("dbo.StudentLessonNotes", "StudentId", "dbo.Users");
            DropForeignKey("dbo.StudentLessonNotes", "LessonId", "dbo.Lessons");
            DropIndex("dbo.StudentLessonNotes", new[] { "StudentId", "UpdatedAtUtc" });
            DropIndex("dbo.StudentLessonNotes", new[] { "StudentId", "LessonId", "UpdatedAtUtc" });
            DropTable("dbo.StudentLessonNotes");
        }
    }
}
