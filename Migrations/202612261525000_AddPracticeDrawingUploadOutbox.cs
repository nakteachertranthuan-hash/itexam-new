using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    public partial class AddPracticeDrawingUploadOutbox : DbMigration
    {
        public override void Up()
        {
            // SQL-owned queue, intentionally not mapped as an EF DbSet. Payload is deleted from
            // each terminal row; active row count and total bytes are bounded by the enqueue gate.
            Sql(@"
CREATE TABLE dbo.PracticeDrawingUploadIntents (
    RequestId uniqueidentifier NOT NULL CONSTRAINT PK_PracticeDrawingUploadIntents PRIMARY KEY,
    TargetKind tinyint NOT NULL,
    TargetId int NOT NULL,
    QuestionId int NOT NULL,
    StudentId int NOT NULL,
    SchoolId int NOT NULL,
    ClassId int NULL,
    ExpectedOpenId uniqueidentifier NULL,
    ExpectedFileId nvarchar(128) NULL,
    ExpectedAnswerRevision bigint NULL,
    ExpectedExpiresAt datetime NULL,
    Payload varbinary(max) NULL,
    PayloadSha256 char(64) NOT NULL,
    PayloadLength int NOT NULL,
    FolderPathJson nvarchar(2048) NOT NULL,
    FileName nvarchar(256) NOT NULL,
    StageFileId nvarchar(128) NULL,
    TerminalState tinyint NOT NULL CONSTRAINT DF_DrawingUpload_TerminalState DEFAULT 0,
    CreatedAtUtc datetime2 NOT NULL,
    AvailableAtUtc datetime2 NULL,
    LeaseUntilUtc datetime2 NULL,
    LeaseToken uniqueidentifier NULL,
    Attempts int NOT NULL CONSTRAINT DF_DrawingUpload_Attempts DEFAULT 0,
    CompletedAtUtc datetime2 NULL,
    AppliedAtLocal datetime NULL,
    ErrorCode nvarchar(64) NULL,
    CleanupFileId nvarchar(128) NULL,
    CleanupRequestId uniqueidentifier NULL,
    CleanupSha256 char(64) NULL,
    CleanupAttempts int NOT NULL CONSTRAINT DF_DrawingUpload_CleanupAttempts DEFAULT 0,
    CONSTRAINT CK_DrawingUpload_Kind CHECK ((TargetKind=1 AND QuestionId=0) OR (TargetKind=2 AND QuestionId>0)),
    CONSTRAINT CK_DrawingUpload_Payload CHECK (PayloadLength>0 AND PayloadLength<=5242880 AND
        ((TerminalState=0 AND Payload IS NOT NULL AND DATALENGTH(Payload)=PayloadLength) OR
        (TerminalState IN (1,2) AND Payload IS NULL))),
    CONSTRAINT CK_DrawingUpload_Outcome CHECK ((TerminalState=0 AND CompletedAtUtc IS NULL AND AppliedAtLocal IS NULL) OR
        (TerminalState=1 AND CompletedAtUtc IS NOT NULL AND AppliedAtLocal IS NOT NULL AND StageFileId IS NOT NULL) OR
        (TerminalState=2 AND CompletedAtUtc IS NOT NULL AND AppliedAtLocal IS NULL))
);
CREATE UNIQUE INDEX UX_DrawingUpload_ActiveStudent ON dbo.PracticeDrawingUploadIntents(StudentId) WHERE TerminalState=0;
CREATE UNIQUE INDEX UX_DrawingUpload_AllocatedId ON dbo.PracticeDrawingUploadIntents(StageFileId) WHERE StageFileId IS NOT NULL;
CREATE INDEX IX_DrawingUpload_Due ON dbo.PracticeDrawingUploadIntents(TerminalState,AvailableAtUtc,LeaseUntilUtc);
CREATE INDEX IX_DrawingUpload_Retention ON dbo.PracticeDrawingUploadIntents(CompletedAtUtc);
");
        }

        public override void Down()
        {
            // Explicit release/rollback must first drain or export pending uploads. Never silently
            // discard image bytes whose acceptance outcome is still pending.
            Sql(@"
IF EXISTS (SELECT 1 FROM dbo.PracticeDrawingUploadIntents WHERE TerminalState=0 OR CleanupFileId IS NOT NULL)
    THROW 51020, 'Drain drawing upload intents and cleanup before rolling back.', 1;
DROP TABLE dbo.PracticeDrawingUploadIntents;
");
        }
    }
}
