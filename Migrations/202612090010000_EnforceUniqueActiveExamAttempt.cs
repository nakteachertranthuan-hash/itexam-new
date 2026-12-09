namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class EnforceUniqueActiveExamAttempt : DbMigration
    {
        public override void Up()
        {
            Sql(@"
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET QUOTED_IDENTIFIER ON;
SET NUMERIC_ROUNDABORT OFF;
CREATE UNIQUE INDEX [UX_ExamAttempts_Active_ExamId_StudentId]
ON [dbo].[ExamAttempts] ([ExamId], [StudentId])
WHERE [Status] = 1;");
        }

        public override void Down()
        {
            DropIndex("dbo.ExamAttempts", "UX_ExamAttempts_Active_ExamId_StudentId");
        }
    }
}
