namespace itexam_v2.Migrations
{
    using System.Data.Entity.Migrations;

    public partial class AddExamSchoolAssignmentAudit : DbMigration
    {
        public override void Up()
        {
            CreateTable(
                "dbo.ExamSchoolAssignments",
                c => new
                {
                    Id = c.Long(nullable: false, identity: true),
                    BatchId = c.Guid(nullable: false),
                    AppliedByUserId = c.Int(nullable: false),
                    AppliedAtUtc = c.DateTime(nullable: false, precision: 7, storeType: "datetime2"),
                    ExamId = c.Int(nullable: false),
                    OldSchoolId = c.Int(),
                    NewSchoolId = c.Int(nullable: false),
                    EvidenceNote = c.String(nullable: false, maxLength: 500)
                })
                .PrimaryKey(t => t.Id)
                .Index(t => t.BatchId)
                .Index(t => t.ExamId);
        }

        public override void Down()
        {
            Sql("IF EXISTS (SELECT 1 FROM dbo.ExamSchoolAssignments WITH (TABLOCKX, HOLDLOCK)) " +
                "THROW 51000, 'Cannot roll back the exam school assignment audit with recorded assignments.', 1;");
            DropTable("dbo.ExamSchoolAssignments");
        }
    }
}
