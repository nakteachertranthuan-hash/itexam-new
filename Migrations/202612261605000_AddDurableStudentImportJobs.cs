using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    public partial class AddDurableStudentImportJobs : DbMigration
    {
        public override void Up()
        {
            // Raw SQL-owned job/row ledger. No student names, usernames, activation codes,
            // raw workbook or credentials in columns. Both protected envelopes use fixed
            // job/owner/scope/ordinal purpose; no work is activated by this migration.
            Sql(@"
CREATE TABLE dbo.AdminStudentImportJobs (
    JobId uniqueidentifier NOT NULL CONSTRAINT PK_AdminStudentImportJobs PRIMARY KEY,
    RequestNonce uniqueidentifier NOT NULL,
    OwnerUserId int NOT NULL,
    OwnerRole int NOT NULL,
    OwnerSchoolId int NULL,
    DestinationSchoolId int NOT NULL,
    SchoolYear nvarchar(20) NULL,
    WorkbookSha256 binary(32) NOT NULL,
    SessionSha256 binary(32) NOT NULL,
    StampSha256 binary(32) NOT NULL,
    ProtectorVersion tinyint NOT NULL,
    State tinyint NOT NULL CONSTRAINT DF_AdminImport_State DEFAULT 0,
    IsTerminal bit NOT NULL CONSTRAINT DF_AdminImport_Terminal DEFAULT 0,
    TotalRows int NOT NULL,
    ProcessedRows int NOT NULL CONSTRAINT DF_AdminImport_Processed DEFAULT 0,
    CreatedRows int NOT NULL CONSTRAINT DF_AdminImport_Created DEFAULT 0,
    ErrorRows int NOT NULL CONSTRAINT DF_AdminImport_Errors DEFAULT 0,
    StoppedRows int NOT NULL CONSTRAINT DF_AdminImport_Stopped DEFAULT 0,
    ReservedCipherBytes bigint NOT NULL,
    InputCipherBytes bigint NOT NULL,
    ResultCipherBytes bigint NOT NULL CONSTRAINT DF_AdminImport_ResultBytes DEFAULT 0,
    CreatedAtUtc datetime2 NOT NULL,
    AvailableAtUtc datetime2 NULL,
    DeadlineUtc datetime2 NOT NULL,
    LeaseToken uniqueidentifier NULL,
    LeaseUntilUtc datetime2 NULL,
    CancelRequestedAtUtc datetime2 NULL,
    CompletedAtUtc datetime2 NULL,
    ReceiptExpiresAtUtc datetime2 NULL,
    MetadataExpiresAtUtc datetime2 NULL,
    PurgedAtUtc datetime2 NULL,
    ReasonCode varchar(48) COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT CK_AdminImport_Identity CHECK (JobId<>'00000000-0000-0000-0000-000000000000' AND
        RequestNonce<>'00000000-0000-0000-0000-000000000000' AND OwnerUserId>0 AND OwnerRole=1 AND DestinationSchoolId>0 AND
        (OwnerSchoolId IS NULL OR OwnerSchoolId=DestinationSchoolId) AND ProtectorVersion=1),
    CONSTRAINT CK_AdminImport_Counts CHECK (TotalRows BETWEEN 1 AND 1000 AND ProcessedRows>=0 AND
        CreatedRows>=0 AND ErrorRows>=0 AND StoppedRows>=0 AND CreatedRows+ErrorRows=ProcessedRows AND
        ProcessedRows+StoppedRows<=TotalRows),
    CONSTRAINT CK_AdminImport_Budget CHECK (ReservedCipherBytes BETWEEN 0 AND 16777216 AND
        InputCipherBytes BETWEEN 0 AND 16777216 AND ResultCipherBytes BETWEEN 0 AND 16777216 AND
        InputCipherBytes+ResultCipherBytes<=ReservedCipherBytes),
    CONSTRAINT CK_AdminImport_Lease CHECK ((LeaseToken IS NULL AND LeaseUntilUtc IS NULL) OR
        (IsTerminal=0 AND LeaseToken IS NOT NULL AND LeaseToken<>'00000000-0000-0000-0000-000000000000' AND LeaseUntilUtc IS NOT NULL AND LeaseUntilUtc<=DeadlineUtc)),
    CONSTRAINT CK_AdminImport_State CHECK (
        (State IN(0,1) AND IsTerminal=0 AND ReasonCode IS NULL AND CompletedAtUtc IS NULL AND ReceiptExpiresAtUtc IS NULL
        AND MetadataExpiresAtUtc IS NULL AND PurgedAtUtc IS NULL AND StoppedRows=0 AND ReservedCipherBytes>0
        AND ((State=0 AND AvailableAtUtc IS NOT NULL AND LeaseToken IS NULL) OR (State=1 AND AvailableAtUtc IS NULL AND LeaseToken IS NOT NULL)))
        OR (State IN(2,3,4,5,6,7) AND IsTerminal=1 AND CompletedAtUtc IS NOT NULL AND ReceiptExpiresAtUtc IS NOT NULL
            AND MetadataExpiresAtUtc IS NOT NULL AND ProcessedRows+StoppedRows=TotalRows
            AND AvailableAtUtc IS NULL AND LeaseToken IS NULL AND LeaseUntilUtc IS NULL AND InputCipherBytes=0
            AND ((State=2 AND StoppedRows=0 AND ReasonCode='completed') OR (State=3 AND ReasonCode='cancelled')
              OR (State=4 AND ReasonCode IN('owner-revoked','scope-hold')) OR (State=5 AND ReasonCode='deadline')
              OR (State=6 AND ReasonCode='protector-hold') OR (State=7 AND ReasonCode='fault-hold')) AND ReasonCode IS NOT NULL)),
    CONSTRAINT CK_AdminImport_Time CHECK (DeadlineUtc>CreatedAtUtc AND DeadlineUtc<=DATEADD(hour,24,CreatedAtUtc) AND
        (AvailableAtUtc IS NULL OR (AvailableAtUtc>=CreatedAtUtc AND AvailableAtUtc<=DeadlineUtc)) AND
        (LeaseUntilUtc IS NULL OR LeaseUntilUtc>=CreatedAtUtc) AND
        (CancelRequestedAtUtc IS NULL OR CancelRequestedAtUtc>=CreatedAtUtc) AND
        (CompletedAtUtc IS NULL OR (CompletedAtUtc>=CreatedAtUtc AND ReceiptExpiresAtUtc=DATEADD(minute,30,CompletedAtUtc)
            AND MetadataExpiresAtUtc=DATEADD(day,7,CompletedAtUtc))) AND
        (PurgedAtUtc IS NULL OR (PurgedAtUtc>=ReceiptExpiresAtUtc AND InputCipherBytes=0 AND ResultCipherBytes=0 AND ReservedCipherBytes=0)))
);
CREATE UNIQUE INDEX UX_AdminImport_ActiveOwner ON dbo.AdminStudentImportJobs(OwnerUserId) WHERE IsTerminal=0;
CREATE UNIQUE INDEX UX_AdminImport_Request ON dbo.AdminStudentImportJobs(OwnerUserId,RequestNonce);
CREATE INDEX IX_AdminImport_Due ON dbo.AdminStudentImportJobs(IsTerminal,AvailableAtUtc,LeaseUntilUtc);
CREATE INDEX IX_AdminImport_Retention ON dbo.AdminStudentImportJobs(IsTerminal,ReceiptExpiresAtUtc,MetadataExpiresAtUtc);

CREATE TABLE dbo.AdminStudentImportRows (
    JobId uniqueidentifier NOT NULL,
    RowOrdinal smallint NOT NULL,
    InputCipherSha256 binary(32) NOT NULL,
    ReservedResultBytes int NOT NULL,
    Outcome tinyint NOT NULL CONSTRAINT DF_AdminImportRow_Outcome DEFAULT 0,
    InputCipher varbinary(max) NULL,
    ResultCipher varbinary(max) NULL,
    CreatedUserId int NULL,
    CompletedAtUtc datetime2 NULL,
    ReceiptPurgedAtUtc datetime2 NULL,
    CONSTRAINT PK_AdminImportRow PRIMARY KEY(JobId,RowOrdinal),
    CONSTRAINT FK_AdminImportRow_Job FOREIGN KEY(JobId) REFERENCES dbo.AdminStudentImportJobs(JobId),
    CONSTRAINT CK_AdminImportRow_Bounds CHECK (RowOrdinal BETWEEN 1 AND 1000 AND ReservedResultBytes BETWEEN 1 AND 24576 AND
        (InputCipher IS NULL OR (DATALENGTH(InputCipher) BETWEEN 1 AND 24576 AND HASHBYTES('SHA2_256',InputCipher)=InputCipherSha256)) AND
        (ResultCipher IS NULL OR DATALENGTH(ResultCipher) BETWEEN 1 AND ReservedResultBytes)),
    CONSTRAINT CK_AdminImportRow_Outcome CHECK (
        (Outcome=0 AND InputCipher IS NOT NULL AND ResultCipher IS NULL AND CreatedUserId IS NULL AND CompletedAtUtc IS NULL AND ReceiptPurgedAtUtc IS NULL)
        OR (Outcome IN(1,2) AND InputCipher IS NULL AND CompletedAtUtc IS NOT NULL AND
            ((Outcome=1 AND CreatedUserId IS NOT NULL AND CreatedUserId>0) OR (Outcome=2 AND CreatedUserId IS NULL)) AND
            ((ResultCipher IS NOT NULL AND ReceiptPurgedAtUtc IS NULL) OR (ResultCipher IS NULL AND ReceiptPurgedAtUtc IS NOT NULL AND ReceiptPurgedAtUtc>=CompletedAtUtc)))
        OR (Outcome=3 AND InputCipher IS NULL AND ResultCipher IS NULL AND CreatedUserId IS NULL AND CompletedAtUtc IS NOT NULL AND ReceiptPurgedAtUtc IS NULL)
    )
);
CREATE INDEX IX_AdminImportRow_Pending ON dbo.AdminStudentImportRows(JobId,Outcome,RowOrdinal);
");
        }

        public override void Down()
        {
            Sql(@"
IF EXISTS (SELECT 1 FROM dbo.AdminStudentImportJobs WHERE IsTerminal=0 OR PurgedAtUtc IS NULL)
    OR EXISTS (SELECT 1 FROM dbo.AdminStudentImportRows WHERE InputCipher IS NOT NULL OR ResultCipher IS NOT NULL)
    THROW 51023, 'Reconcile active imports and purge protected receipts before rolling back.', 1;
DROP TABLE dbo.AdminStudentImportRows;
DROP TABLE dbo.AdminStudentImportJobs;
");
        }
    }
}
