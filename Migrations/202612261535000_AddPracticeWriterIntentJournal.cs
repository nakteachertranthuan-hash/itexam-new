using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    public partial class AddPracticeWriterIntentJournal : DbMigration
    {
        public override void Up()
        {
            // SQL-owned recovery journal; an uncertain remote writer effect is never TTL-deleted.
            Sql(@"
CREATE TABLE dbo.PracticeWriterIntents (
    GenerationId uniqueidentifier NOT NULL CONSTRAINT PK_PracticeWriterIntents PRIMARY KEY,
    JobId int NOT NULL,
    TargetKind tinyint NOT NULL,
    TargetId int NOT NULL,
    StudentId int NOT NULL,
    SchoolId int NOT NULL,
    AppType int NOT NULL,
    RequestKey nvarchar(64) NULL,
    ExpectedFileId nvarchar(128) NULL,
    ExpectedPermissionId nvarchar(256) NULL,
    StudentEmailHash char(64) NULL,
    CreatedAtUtc datetime2 NOT NULL,
    ObservedFileId nvarchar(128) NULL,
    ObservedPermissionId nvarchar(256) NULL,
    ObservedAtUtc datetime2 NULL,
    AppliedAtUtc datetime2 NULL,
    CompletedAtUtc datetime2 NULL,
    VerifiedAtUtc datetime2 NULL,
    AvailableAtUtc datetime2 NULL,
    RecoveryLeaseToken uniqueidentifier NULL,
    RecoveryLeaseUntilUtc datetime2 NULL,
    RecoveryUncertain bit NOT NULL CONSTRAINT DF_PracticeWriter_RecoveryUncertain DEFAULT 0,
    RearmPending bit NOT NULL CONSTRAINT DF_PracticeWriter_RearmPending DEFAULT 0,
    Attempts int NOT NULL CONSTRAINT DF_PracticeWriter_Attempts DEFAULT 0,
    ErrorCode nvarchar(64) NULL,
    CONSTRAINT CK_PracticeWriter_Identity CHECK (TargetKind IN (1,2) AND
        ((RequestKey IS NOT NULL AND ExpectedFileId IS NULL) OR
         (RequestKey IS NULL AND ExpectedFileId IS NOT NULL))),
    CONSTRAINT CK_PracticeWriter_Observation CHECK ((ObservedAtUtc IS NULL AND ObservedFileId IS NULL AND ObservedPermissionId IS NULL)
        OR (ObservedAtUtc IS NOT NULL AND ObservedFileId IS NOT NULL AND ObservedPermissionId IS NOT NULL)),
    CONSTRAINT CK_PracticeWriter_Completion CHECK ((AppliedAtUtc IS NULL OR ObservedAtUtc IS NOT NULL) AND
        (CompletedAtUtc IS NULL OR (ObservedAtUtc IS NOT NULL AND VerifiedAtUtc IS NOT NULL AND RecoveryUncertain=0)))
);
CREATE INDEX IX_PracticeWriter_Target ON dbo.PracticeWriterIntents(TargetKind,TargetId,CompletedAtUtc);
CREATE INDEX IX_PracticeWriter_Due ON dbo.PracticeWriterIntents(CompletedAtUtc,AvailableAtUtc,RecoveryLeaseUntilUtc);
");
        }

        public override void Down()
        {
            Sql(@"
IF EXISTS (SELECT 1 FROM dbo.PracticeWriterIntents WHERE CompletedAtUtc IS NULL)
    THROW 51021, 'Reconcile unresolved writer intents before rolling back.', 1;
DROP TABLE dbo.PracticeWriterIntents;
");
        }
    }
}
