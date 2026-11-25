namespace itexam_v2.Migrations
{
    using System;
    using System.Data.Entity.Migrations;
    
    public partial class AddStudentPracticeGrading : DbMigration
    {
        public override void Up()
        {
            AddColumn("dbo.StudentPractices", "Score", c => c.Decimal(precision: 4, scale: 2));
            AddColumn("dbo.StudentPractices", "TeacherFeedback", c => c.String(maxLength: 1000));
            AddColumn("dbo.StudentPractices", "GradedAt", c => c.DateTime());
            AddColumn("dbo.StudentPractices", "GradedByUserId", c => c.Int());
            CreateIndex("dbo.StudentPractices", "GradedByUserId");
            AddForeignKey("dbo.StudentPractices", "GradedByUserId", "dbo.Users", "Id");
        }
        
        public override void Down()
        {
            DropForeignKey("dbo.StudentPractices", "GradedByUserId", "dbo.Users");
            DropIndex("dbo.StudentPractices", new[] { "GradedByUserId" });
            DropColumn("dbo.StudentPractices", "GradedByUserId");
            DropColumn("dbo.StudentPractices", "GradedAt");
            DropColumn("dbo.StudentPractices", "TeacherFeedback");
            DropColumn("dbo.StudentPractices", "Score");
        }
    }
}
