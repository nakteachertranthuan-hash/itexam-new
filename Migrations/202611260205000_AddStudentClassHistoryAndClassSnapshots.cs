namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddStudentClassHistoryAndClassSnapshots : DbMigration
    {
        public override void Up()
        {
            CreateTable(
                "dbo.StudentClassHistories",
                c => new
                {
                    Id = c.Int(nullable: false, identity: true),
                    StudentId = c.Int(nullable: false),
                    ClassId = c.Int(nullable: false),
                    SchoolId = c.Int(nullable: false),
                    SchoolYear = c.String(nullable: false, maxLength: 20),
                    Grade = c.Int(nullable: false),
                    EffectiveFrom = c.DateTime(nullable: false),
                    EffectiveTo = c.DateTime(),
                    Status = c.Int(nullable: false),
                    RolloverBatchId = c.String(maxLength: 64, unicode: false),
                    Note = c.String(maxLength: 500),
                    CreatedByUserId = c.Int(),
                    CreatedAt = c.DateTime(nullable: false)
                })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Users", t => t.CreatedByUserId)
                .ForeignKey("dbo.Schools", t => t.SchoolId)
                .ForeignKey("dbo.Classes", t => t.ClassId)
                .ForeignKey("dbo.Users", t => t.StudentId)
                .Index(t => new { t.ClassId, t.SchoolYear })
                .Index(t => new { t.StudentId, t.EffectiveFrom })
                .Index(t => new { t.SchoolId, t.SchoolYear })
                .Index(t => t.CreatedByUserId);

            AddColumn("dbo.ExamAttempts", "ClassId", c => c.Int());
            CreateIndex("dbo.ExamAttempts", "ClassId");
            AddForeignKey("dbo.ExamAttempts", "ClassId", "dbo.Classes", "Id");

            AddColumn("dbo.StudentPractices", "ClassId", c => c.Int());
            CreateIndex("dbo.StudentPractices", "ClassId");
            AddForeignKey("dbo.StudentPractices", "ClassId", "dbo.Classes", "Id");

            Sql(@"
INSERT INTO dbo.StudentClassHistories (StudentId, ClassId, SchoolId, SchoolYear, Grade, EffectiveFrom, EffectiveTo, Status, CreatedAt)
SELECT u.Id, u.ClassId, c.SchoolId, c.SchoolYear, c.Grade, u.CreatedAt, NULL, 1, GETDATE()
FROM dbo.Users u
INNER JOIN dbo.Classes c ON c.Id = u.ClassId
WHERE u.Role = 3 AND u.ClassId IS NOT NULL
  AND NOT EXISTS (
      SELECT 1 FROM dbo.StudentClassHistories h
      WHERE h.StudentId = u.Id AND h.ClassId = u.ClassId AND h.EffectiveTo IS NULL
  );");

            Sql(@"
UPDATE a
SET a.ClassId = u.ClassId
FROM dbo.ExamAttempts a
INNER JOIN dbo.Users u ON u.Id = a.StudentId
WHERE a.ClassId IS NULL AND u.ClassId IS NOT NULL;");

            Sql(@"
UPDATE p
SET p.ClassId = u.ClassId
FROM dbo.StudentPractices p
INNER JOIN dbo.Users u ON u.Id = p.StudentId
WHERE p.ClassId IS NULL AND u.ClassId IS NOT NULL;");
        }

        public override void Down()
        {
            DropForeignKey("dbo.StudentPractices", "ClassId", "dbo.Classes");
            DropIndex("dbo.StudentPractices", new[] { "ClassId" });
            DropColumn("dbo.StudentPractices", "ClassId");

            DropForeignKey("dbo.ExamAttempts", "ClassId", "dbo.Classes");
            DropIndex("dbo.ExamAttempts", new[] { "ClassId" });
            DropColumn("dbo.ExamAttempts", "ClassId");

            DropForeignKey("dbo.StudentClassHistories", "StudentId", "dbo.Users");
            DropForeignKey("dbo.StudentClassHistories", "ClassId", "dbo.Classes");
            DropForeignKey("dbo.StudentClassHistories", "SchoolId", "dbo.Schools");
            DropForeignKey("dbo.StudentClassHistories", "CreatedByUserId", "dbo.Users");
            DropIndex("dbo.StudentClassHistories", new[] { "CreatedByUserId" });
            DropIndex("dbo.StudentClassHistories", new[] { "SchoolId", "SchoolYear" });
            DropIndex("dbo.StudentClassHistories", new[] { "StudentId", "EffectiveFrom" });
            DropIndex("dbo.StudentClassHistories", new[] { "ClassId", "SchoolYear" });
            DropTable("dbo.StudentClassHistories");
        }
    }
}
