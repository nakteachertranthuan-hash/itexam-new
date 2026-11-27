namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddPracticeStorageV2 : DbMigration
    {
        public override void Up()
        {
            CreateTable(
                "dbo.PracticeDriveFolders",
                c => new
                    {
                        Id = c.Int(nullable: false, identity: true),
                        FolderKey = c.String(nullable: false, maxLength: 200, unicode: false),
                        FolderId = c.String(nullable: false, maxLength: 128, unicode: false),
                        CreatedAt = c.DateTime(nullable: false),
                    })
                .PrimaryKey(t => t.Id)
                .Index(t => t.FolderKey, unique: true);

            AddColumn("dbo.StudentPractices", "StorageVersion", c => c.Int(nullable: false, defaultValue: 1));
            AddColumn("dbo.StudentPractices", "DrawingFileId", c => c.String(maxLength: 128, unicode: false));
            AddColumn("dbo.ExamPracticeArtifacts", "StorageVersion", c => c.Int(nullable: false, defaultValue: 1));
            AddColumn("dbo.ExamPracticeArtifacts", "DrawingFileId", c => c.String(maxLength: 128, unicode: false));
        }

        public override void Down()
        {
            DropColumn("dbo.ExamPracticeArtifacts", "DrawingFileId");
            DropColumn("dbo.ExamPracticeArtifacts", "StorageVersion");
            DropColumn("dbo.StudentPractices", "DrawingFileId");
            DropColumn("dbo.StudentPractices", "StorageVersion");
            DropIndex("dbo.PracticeDriveFolders", new[] { "FolderKey" });
            DropTable("dbo.PracticeDriveFolders");
        }
    }
}
