using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    public partial class AddPracticeClosureIntents : DbMigration
    {
        public override void Up()
        {
            // SQL-owned, additive explicit close/pause/submit intent. All new instants UTC.
            // Expected* datetime values are copied from existing legacy columns for exact CAS.
            Sql(@"
CREATE TABLE dbo.PracticeClosureIntents (
 RequestId uniqueidentifier NOT NULL CONSTRAINT PK_PracticeClosureIntents PRIMARY KEY,
 PracticeId int NOT NULL,
 StudentId int NOT NULL,
 SchoolId int NOT NULL,
 TopicId int NOT NULL,
 SubjectId int NOT NULL,
 ClassId int NULL,
 AppType int NOT NULL,
 StorageVersion int NOT NULL,
 OpenGeneration uniqueidentifier NULL,
 CloudFileId nvarchar(128) NULL,
 DrawingFileId nvarchar(128) NULL,
 PermissionId nvarchar(64) NULL,
 ExpectedEditExpiresAt datetime NULL,
 ExpectedClosedAt datetime NULL,
 ExpectedGradedAt datetime NULL,
 ExpectedStatus int NOT NULL,
 ExpectedAccessMode int NOT NULL,
 ActorId int NOT NULL,
 ActorRole int NOT NULL,
 ActorSchoolId int NULL,
 ActorClassId int NULL,
 RequestedSubmit bit NOT NULL,
 Operation tinyint NOT NULL,
 State tinyint NOT NULL CONSTRAINT DF_ClosureIntent_State DEFAULT 0,
 CreatedAtUtc datetime2 NOT NULL,
 AvailableAtUtc datetime2 NULL,
 LeaseToken uniqueidentifier NULL,
 LeaseUntilUtc datetime2 NULL,
 Attempts int NOT NULL CONSTRAINT DF_ClosureIntent_Attempts DEFAULT 0,
 AttemptStartedAtUtc datetime2 NULL,
 ObservedAtUtc datetime2 NULL,
 VerifiedAtUtc datetime2 NULL,
 AppliedAtUtc datetime2 NULL,
 CompletedAtUtc datetime2 NULL,
 Indeterminate bit NOT NULL CONSTRAINT DF_ClosureIntent_Indeterminate DEFAULT 0,
 ErrorCode nvarchar(64) NULL,
 CONSTRAINT CK_ClosureIntent_Operation CHECK (Operation IN (1,2)),
 CONSTRAINT CK_ClosureIntent_Lease CHECK ((LeaseToken IS NULL AND LeaseUntilUtc IS NULL) OR
    (LeaseToken IS NOT NULL AND LeaseUntilUtc IS NOT NULL)),
 CONSTRAINT CK_ClosureIntent_Outcome CHECK (
    (State IN (0,2) AND AppliedAtUtc IS NULL AND CompletedAtUtc IS NULL) OR
    (State=1 AND AppliedAtUtc IS NOT NULL AND CompletedAtUtc IS NOT NULL AND VerifiedAtUtc IS NOT NULL AND ObservedAtUtc IS NOT NULL) OR
    (State=3 AND AppliedAtUtc IS NULL AND CompletedAtUtc IS NOT NULL))
);
CREATE UNIQUE INDEX UX_ClosureIntent_ActivePractice ON dbo.PracticeClosureIntents(PracticeId) WHERE CompletedAtUtc IS NULL;
CREATE INDEX IX_ClosureIntent_Due ON dbo.PracticeClosureIntents(State,AvailableAtUtc,LeaseUntilUtc);
CREATE INDEX IX_ClosureIntent_Receipt ON dbo.PracticeClosureIntents(PracticeId,ActorId,RequestedSubmit,OpenGeneration,CreatedAtUtc);
CREATE INDEX IX_ClosureIntent_Retention ON dbo.PracticeClosureIntents(CompletedAtUtc);
");
        }

        public override void Down()
        {
            Sql(@"
IF EXISTS (SELECT 1 FROM dbo.PracticeClosureIntents WHERE CompletedAtUtc IS NULL OR Indeterminate=1)
    THROW 51022, 'Reconcile active or indeterminate practice closure intents before rolling back.', 1;
DROP TABLE dbo.PracticeClosureIntents;
");
        }
    }
}
