namespace itexam_v2.Migrations
{
    using System;
    using System.Data.Entity.Migrations;

    public partial class AddSubjectAndTeacherClassScope : DbMigration
    {
        public override void Up()
        {
            CreateTable(
                "dbo.Subjects",
                c => new
                {
                    Id = c.Int(nullable: false, identity: true),
                    SubjectCode = c.String(nullable: false, maxLength: 30),
                    SubjectName = c.String(nullable: false, maxLength: 150),
                    IsActive = c.Boolean(nullable: false),
                    CreatedAt = c.DateTime(nullable: false),
                })
                .PrimaryKey(t => t.Id)
                .Index(t => t.SubjectCode, unique: true, name: "UX_Subjects_SubjectCode");

            // 1. Seed môn Tin học (Id = 1) và Tiếng Anh (Id = 2) NGAY SAU KHI TẠO BẢNG dbo.Subjects
            Sql(@"
                SET IDENTITY_INSERT dbo.Subjects ON;
                IF NOT EXISTS (SELECT 1 FROM dbo.Subjects WHERE Id = 1)
                    INSERT INTO dbo.Subjects (Id, SubjectCode, SubjectName, IsActive, CreatedAt)
                    VALUES (1, N'TIN', N'Tin học', 1, GETDATE());
                IF NOT EXISTS (SELECT 1 FROM dbo.Subjects WHERE Id = 2)
                    INSERT INTO dbo.Subjects (Id, SubjectCode, SubjectName, IsActive, CreatedAt)
                    VALUES (2, N'ANH', N'Tiếng Anh', 1, GETDATE());
                SET IDENTITY_INSERT dbo.Subjects OFF;
            ");

            CreateTable(
                "dbo.TeacherClassAssignments",
                c => new
                {
                    Id = c.Int(nullable: false, identity: true),
                    TeacherId = c.Int(nullable: false),
                    ClassId = c.Int(nullable: false),
                    SubjectId = c.Int(nullable: false),
                    SchoolYear = c.String(nullable: false, maxLength: 20),
                    IsActive = c.Boolean(nullable: false),
                    AssignedAt = c.DateTime(nullable: false),
                    AssignedByUserId = c.Int(),
                })
                .PrimaryKey(t => t.Id)
                .ForeignKey("dbo.Users", t => t.AssignedByUserId)
                .ForeignKey("dbo.Classes", t => t.ClassId)
                .ForeignKey("dbo.Subjects", t => t.SubjectId)
                .ForeignKey("dbo.Users", t => t.TeacherId)
                .Index(t => new { t.TeacherId, t.ClassId, t.SubjectId, t.SchoolYear }, unique: true, name: "UX_TeacherClassAssignment_Scope")
                .Index(t => t.AssignedByUserId);

            // 2. Bổ sung cột mới (Bắt buộc có defaultValue: 1 cho các cột SubjectId không null)
            AddColumn("dbo.Users", "SubjectId", c => c.Int());
            AddColumn("dbo.Exams", "SchoolId", c => c.Int());
            AddColumn("dbo.Exams", "SubjectId", c => c.Int(nullable: false, defaultValue: 1));
            AddColumn("dbo.Questions", "SchoolId", c => c.Int());
            AddColumn("dbo.Questions", "SubjectId", c => c.Int(nullable: false, defaultValue: 1));
            AddColumn("dbo.Lessons", "SchoolId", c => c.Int());
            AddColumn("dbo.Lessons", "SubjectId", c => c.Int(nullable: false, defaultValue: 1));
            AddColumn("dbo.PracticeTopics", "SubjectId", c => c.Int(nullable: false, defaultValue: 1));
            AddColumn("dbo.PracticeTopics", "SchoolId", c => c.Int());

            CreateIndex("dbo.Users", "SubjectId");
            CreateIndex("dbo.Exams", "SchoolId");
            CreateIndex("dbo.Exams", "SubjectId");
            CreateIndex("dbo.Questions", "SchoolId");
            CreateIndex("dbo.Questions", "SubjectId");
            CreateIndex("dbo.Lessons", "SchoolId");
            CreateIndex("dbo.Lessons", "SubjectId");
            CreateIndex("dbo.PracticeTopics", "SubjectId");
            CreateIndex("dbo.PracticeTopics", "SchoolId");

            AddForeignKey("dbo.Users", "SubjectId", "dbo.Subjects", "Id");
            AddForeignKey("dbo.Questions", "SchoolId", "dbo.Schools", "Id");
            AddForeignKey("dbo.Questions", "SubjectId", "dbo.Subjects", "Id");
            AddForeignKey("dbo.Exams", "SchoolId", "dbo.Schools", "Id");
            AddForeignKey("dbo.Exams", "SubjectId", "dbo.Subjects", "Id");
            AddForeignKey("dbo.Lessons", "SchoolId", "dbo.Schools", "Id");
            AddForeignKey("dbo.Lessons", "SubjectId", "dbo.Subjects", "Id");
            AddForeignKey("dbo.PracticeTopics", "SchoolId", "dbo.Schools", "Id");
            AddForeignKey("dbo.PracticeTopics", "SubjectId", "dbo.Subjects", "Id");
        }

        public override void Down()
        {
            DropForeignKey("dbo.PracticeTopics", "SubjectId", "dbo.Subjects");
            DropForeignKey("dbo.PracticeTopics", "SchoolId", "dbo.Schools");
            DropForeignKey("dbo.Lessons", "SubjectId", "dbo.Subjects");
            DropForeignKey("dbo.Lessons", "SchoolId", "dbo.Schools");
            DropForeignKey("dbo.Exams", "SubjectId", "dbo.Subjects");
            DropForeignKey("dbo.Exams", "SchoolId", "dbo.Schools");
            DropForeignKey("dbo.Questions", "SubjectId", "dbo.Subjects");
            DropForeignKey("dbo.Questions", "SchoolId", "dbo.Schools");
            DropForeignKey("dbo.Users", "SubjectId", "dbo.Subjects");
            DropForeignKey("dbo.TeacherClassAssignments", "TeacherId", "dbo.Users");
            DropForeignKey("dbo.TeacherClassAssignments", "SubjectId", "dbo.Subjects");
            DropForeignKey("dbo.TeacherClassAssignments", "ClassId", "dbo.Classes");
            DropForeignKey("dbo.TeacherClassAssignments", "AssignedByUserId", "dbo.Users");
            DropIndex("dbo.PracticeTopics", new[] { "SchoolId" });
            DropIndex("dbo.PracticeTopics", new[] { "SubjectId" });
            DropIndex("dbo.Lessons", new[] { "SchoolId" });
            DropIndex("dbo.Lessons", new[] { "SubjectId" });
            DropIndex("dbo.Questions", new[] { "SchoolId" });
            DropIndex("dbo.Questions", new[] { "SubjectId" });
            DropIndex("dbo.Exams", new[] { "SchoolId" });
            DropIndex("dbo.Exams", new[] { "SubjectId" });
            DropIndex("dbo.TeacherClassAssignments", new[] { "AssignedByUserId" });
            DropIndex("dbo.TeacherClassAssignments", "UX_TeacherClassAssignment_Scope");
            DropIndex("dbo.Subjects", "UX_Subjects_SubjectCode");
            DropIndex("dbo.Users", new[] { "SubjectId" });
            DropColumn("dbo.PracticeTopics", "SchoolId");
            DropColumn("dbo.PracticeTopics", "SubjectId");
            DropColumn("dbo.Lessons", "SubjectId");
            DropColumn("dbo.Lessons", "SchoolId");
            DropColumn("dbo.Questions", "SubjectId");
            DropColumn("dbo.Questions", "SchoolId");
            DropColumn("dbo.Exams", "SubjectId");
            DropColumn("dbo.Exams", "SchoolId");
            DropColumn("dbo.Users", "SubjectId");
            DropTable("dbo.TeacherClassAssignments");
            DropTable("dbo.Subjects");
        }
    }
}