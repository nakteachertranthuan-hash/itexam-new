using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    public partial class AddWrongPracticeSnapshotIdentity : DbMigration
    {
        public override void Up()
        {
            // Unknown legacy progress remains unknown. No inferred identity, backfill or FK.
            AddColumn("dbo.StudentWrongQuestionProgresses", "LastPracticedSnapshotAnswerId", c => c.Int());
        }

        public override void Down()
        {
            DropColumn("dbo.StudentWrongQuestionProgresses", "LastPracticedSnapshotAnswerId");
        }
    }
}
