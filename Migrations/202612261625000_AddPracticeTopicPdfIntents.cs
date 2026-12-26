using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    // Raw schema preparation only. No EF model, controller, provider, worker or marker activation.
    public partial class AddPracticeTopicPdfIntents : DbMigration
    {
        internal const string RollbackGuardSql = @"
IF OBJECT_ID(N'dbo.PracticeTopicPdfIntents',N'U') IS NULL
 OR OBJECT_ID(N'dbo.PracticeTopicPdfBudget',N'U') IS NULL
 OR COL_LENGTH(N'dbo.PracticeTopics',N'AuthoringVersion') IS NULL
 THROW 51031, 'Topic PDF schema cannot be safely rolled back.', 1;
IF EXISTS (SELECT 1 FROM dbo.PracticeTopicPdfIntents)
 OR (SELECT COUNT(*) FROM dbo.PracticeTopicPdfBudget WHERE Id=1 AND [RowCount]=0 AND ActiveCount=0
      AND StoredBytes=0 AND PotentialObjects=0 AND PotentialBytes=0)<>1
 OR (SELECT COUNT(*) FROM dbo.PracticeTopicPdfBudget)<>1
 OR EXISTS (SELECT 1 FROM sys.extended_properties WHERE name=N'ITExam.PracticeTopicPdfActivation')
 OR NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'dbo.PracticeTopicPdfIntents')
      AND name=N'CK_TopicPdf_Dormant' AND is_disabled=0 AND is_not_trusted=0
      AND REPLACE(REPLACE(REPLACE(definition,N'(',N''),N')',N''),N' ',N'')=N'1=0')
 OR NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'dbo.PracticeTopicPdfBudget')
      AND name=N'CK_TopicPdfBudget_Dormant' AND is_disabled=0 AND is_not_trusted=0
      AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(definition,N'(',N''),N')',N''),N' ',N''),N'[',N''),N']',N''))
           COLLATE Latin1_General_100_BIN2=N'ROWCOUNT=0ANDACTIVECOUNT=0ANDSTOREDBYTES=0ANDPOTENTIALOBJECTS=0ANDPOTENTIALBYTES=0')
 OR NOT EXISTS (SELECT 1 FROM sys.triggers WHERE parent_id=OBJECT_ID(N'dbo.PracticeTopicPdfIntents')
      AND name=N'TR_TopicPdf_Account' AND is_disabled=0)
 OR NOT EXISTS (SELECT 1 FROM sys.triggers WHERE parent_id=OBJECT_ID(N'dbo.PracticeTopicPdfBudget')
      AND name=N'TR_TopicPdfBudget_NoDirectWrite' AND is_disabled=0)
 OR NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.PracticeTopics')
      AND name=N'AuthoringVersion' AND system_type_id=189 AND max_length=8 AND is_nullable=0)
 THROW 51031, 'Reconcile topic PDF history and dormant barriers before rolling back.', 1;
";

        public override void Up()
        {
            // SQL rowversion is a new opaque token, not a clock or inferred historical revision.
            Sql(@"ALTER TABLE dbo.PracticeTopics ADD AuthoringVersion rowversion NOT NULL;");
            Sql(@"
CREATE TABLE dbo.PracticeTopicPdfBudget (
 Id tinyint NOT NULL CONSTRAINT PK_TopicPdfBudget PRIMARY KEY,
 [RowCount] bigint NOT NULL, ActiveCount bigint NOT NULL, StoredBytes bigint NOT NULL,
 PotentialObjects bigint NOT NULL, PotentialBytes bigint NOT NULL,
 CONSTRAINT CK_TopicPdfBudget_Singleton CHECK(Id=1),
 CONSTRAINT CK_TopicPdfBudget_Caps CHECK([RowCount] BETWEEN 0 AND 1024 AND ActiveCount BETWEEN 0 AND 32
     AND StoredBytes BETWEEN 0 AND 134217728 AND PotentialObjects BETWEEN 0 AND 64
     AND PotentialBytes BETWEEN 0 AND 536870912 AND ActiveCount<=[RowCount] AND PotentialObjects<=[RowCount]),
 CONSTRAINT CK_TopicPdfBudget_Dormant CHECK([RowCount]=0 AND ActiveCount=0 AND StoredBytes=0 AND PotentialObjects=0 AND PotentialBytes=0)
);
INSERT dbo.PracticeTopicPdfBudget VALUES(1,0,0,0,0,0);
");
            Sql(@"
CREATE TABLE dbo.PracticeTopicPdfIntents (
 RequestId uniqueidentifier NOT NULL CONSTRAINT PK_TopicPdfIntent PRIMARY KEY,
 TopicId int NOT NULL, SchoolId int NOT NULL, SubjectId int NOT NULL,
 ActorId int NOT NULL, ActorSchoolId int NOT NULL, ActorRole int NOT NULL,
 ExpectedVersion binary(8) NOT NULL,
 PriorGrade int NOT NULL, PriorAppType int NOT NULL,
 PriorTitle nvarchar(300) COLLATE Latin1_General_100_BIN2 NOT NULL,
 PriorInstructionsHtml nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
 PriorInstructionFileId varchar(128) COLLATE Latin1_General_100_BIN2 NULL,
 PriorInstructionFileName nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
 PriorTemplateFileId varchar(128) COLLATE Latin1_General_100_BIN2 NULL,
 PriorUploadedTemplateName nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
 PriorDurationMinutes int NOT NULL, PriorIsPublished bit NOT NULL,
 PriorCreatedByUserId int NOT NULL, PriorCreatedAt datetime NOT NULL,
 RequestedGrade int NOT NULL, RequestedTitle nvarchar(300) COLLATE Latin1_General_100_BIN2 NOT NULL,
 RequestedDurationMinutes int NOT NULL,
 RequestedInstructionsHtml nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
 RequestedPdfName nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
 Payload varbinary(max) NULL, PayloadLength int NOT NULL, PayloadSha256 binary(32) NOT NULL,
 State tinyint NOT NULL CONSTRAINT DF_TopicPdf_State DEFAULT(0),
 CreatedAtUtc datetime2(7) NOT NULL, AvailableAtUtc datetime2(7) NULL,
 LeaseToken uniqueidentifier NULL, LeaseUntilUtc datetime2(7) NULL,
 FolderId varchar(128) COLLATE Latin1_General_100_BIN2 NULL,
 AllocatedFileId varchar(128) COLLATE Latin1_General_100_BIN2 NULL,
 Attempts int NOT NULL CONSTRAINT DF_TopicPdf_Attempts DEFAULT(0),
 AttemptStartedAtUtc datetime2(7) NULL, ObservedAtUtc datetime2(7) NULL,
 Indeterminate bit NOT NULL CONSTRAINT DF_TopicPdf_Indeterminate DEFAULT(0),
 VerifiedAtUtc datetime2(7) NULL, VerifiedFileId varchar(128) COLLATE Latin1_General_100_BIN2 NULL,
 VerifiedFolderId varchar(128) COLLATE Latin1_General_100_BIN2 NULL,
 VerifiedSha256 binary(32) NULL, VerifiedLength int NULL, VerifiedOwnerOnly bit NULL,
 VerifiedRequestId uniqueidentifier NULL, VerifiedTopicId int NULL, VerifiedSchoolId int NULL,
 VerifiedMimeType varchar(32) COLLATE Latin1_General_100_BIN2 NULL,
 VerifiedMarkerRole varchar(32) COLLATE Latin1_General_100_BIN2 NULL,
 CompletedAtUtc datetime2(7) NULL, AppliedAtUtc datetime2(7) NULL, AppliedVersion binary(8) NULL,
 StoredBytes AS (COALESCE(CONVERT(bigint,DATALENGTH(PriorTitle)),0)+
        COALESCE(CONVERT(bigint,DATALENGTH(PriorInstructionsHtml)),0)+
        COALESCE(CONVERT(bigint,DATALENGTH(PriorInstructionFileId)),0)+
        COALESCE(CONVERT(bigint,DATALENGTH(PriorInstructionFileName)),0)+
        COALESCE(CONVERT(bigint,DATALENGTH(PriorTemplateFileId)),0)+
        COALESCE(CONVERT(bigint,DATALENGTH(PriorUploadedTemplateName)),0)+
        COALESCE(CONVERT(bigint,DATALENGTH(RequestedTitle)),0)+
        COALESCE(CONVERT(bigint,DATALENGTH(RequestedInstructionsHtml)),0)+
        COALESCE(CONVERT(bigint,DATALENGTH(RequestedPdfName)),0)+
        COALESCE(CONVERT(bigint,DATALENGTH(AllocatedFileId)),0)+
        COALESCE(CONVERT(bigint,DATALENGTH(FolderId)),0)+
        COALESCE(CONVERT(bigint,DATALENGTH(Payload)),0)+
        COALESCE(CONVERT(bigint,DATALENGTH(VerifiedFileId)),0)+
        COALESCE(CONVERT(bigint,DATALENGTH(VerifiedFolderId)),0)+
        COALESCE(CONVERT(bigint,DATALENGTH(VerifiedMimeType)),0)+COALESCE(CONVERT(bigint,DATALENGTH(VerifiedMarkerRole)),0)),
 CONSTRAINT CK_TopicPdf_Dormant CHECK(1=0),
 CONSTRAINT CK_TopicPdf_Scope CHECK(RequestId<>'00000000-0000-0000-0000-000000000000' AND TopicId>0 AND SchoolId>0
    AND SubjectId>0 AND ActorId>0 AND ActorSchoolId=SchoolId AND ActorRole=2 AND PriorCreatedByUserId>0
    AND PriorAppType IN(1,2,3,4) AND RequestedGrade BETWEEN 1 AND 12
    AND RequestedDurationMinutes BETWEEN 5 AND 180 AND DATALENGTH(RequestedTitle)>0
    AND DATALENGTH(RequestedTitle)=DATALENGTH(LTRIM(RTRIM(RequestedTitle)))
    AND DATALENGTH(RequestedPdfName)>8 AND RIGHT(RequestedPdfName,4)=N'.pdf'
    AND (PriorInstructionsHtml IS NULL OR DATALENGTH(PriorInstructionsHtml)<=8388608)
    AND (RequestedInstructionsHtml IS NULL OR DATALENGTH(RequestedInstructionsHtml)<=8388608)),
 CONSTRAINT CK_TopicPdf_Payload CHECK(PayloadLength BETWEEN 8 AND 20971520 AND
    ((State IN(0,2) AND Payload IS NOT NULL AND DATALENGTH(Payload)=PayloadLength AND HASHBYTES('SHA2_256',Payload) IS NOT NULL AND HASHBYTES('SHA2_256',Payload)=PayloadSha256)
     OR (State IN(1,3,4) AND Payload IS NULL))),
 CONSTRAINT CK_TopicPdf_Stage CHECK(
    (FolderId IS NULL OR (DATALENGTH(FolderId)>0 AND FolderId NOT LIKE '%[^A-Za-z0-9_-]%' AND DATALENGTH(FolderId)=DATALENGTH(RTRIM(FolderId))))
    AND (AllocatedFileId IS NULL OR (FolderId IS NOT NULL AND DATALENGTH(AllocatedFileId)>0
       AND AllocatedFileId NOT LIKE '%[^A-Za-z0-9_-]%' AND DATALENGTH(AllocatedFileId)=DATALENGTH(RTRIM(AllocatedFileId))
       AND (PriorInstructionFileId IS NULL OR AllocatedFileId<>PriorInstructionFileId)
       AND (PriorTemplateFileId IS NULL OR AllocatedFileId<>PriorTemplateFileId)))
    AND Attempts>=0
    AND ((Attempts=0 AND AttemptStartedAtUtc IS NULL AND ObservedAtUtc IS NULL AND Indeterminate=0)
      OR (Attempts>0 AND AllocatedFileId IS NOT NULL AND AttemptStartedAtUtc IS NOT NULL AND AttemptStartedAtUtc>=CreatedAtUtc
          AND (ObservedAtUtc IS NULL OR ObservedAtUtc>=AttemptStartedAtUtc)))
    AND ((VerifiedAtUtc IS NULL AND VerifiedFileId IS NULL AND VerifiedFolderId IS NULL AND VerifiedSha256 IS NULL
       AND VerifiedLength IS NULL AND VerifiedOwnerOnly IS NULL AND VerifiedRequestId IS NULL AND VerifiedTopicId IS NULL
       AND VerifiedSchoolId IS NULL AND VerifiedMimeType IS NULL AND VerifiedMarkerRole IS NULL)
      OR (VerifiedAtUtc IS NOT NULL AND ObservedAtUtc IS NOT NULL AND VerifiedAtUtc>=ObservedAtUtc
       AND VerifiedFileId IS NOT NULL AND AllocatedFileId IS NOT NULL AND VerifiedFileId=AllocatedFileId
       AND DATALENGTH(VerifiedFileId)=DATALENGTH(AllocatedFileId)
       AND VerifiedFolderId IS NOT NULL AND FolderId IS NOT NULL AND VerifiedFolderId=FolderId
       AND DATALENGTH(VerifiedFolderId)=DATALENGTH(FolderId)
       AND VerifiedSha256 IS NOT NULL AND VerifiedSha256=PayloadSha256
       AND VerifiedLength IS NOT NULL AND VerifiedLength=PayloadLength AND VerifiedOwnerOnly IS NOT NULL AND VerifiedOwnerOnly=1
       AND VerifiedRequestId IS NOT NULL AND VerifiedRequestId=RequestId AND VerifiedTopicId IS NOT NULL AND VerifiedTopicId=TopicId
       AND VerifiedSchoolId IS NOT NULL AND VerifiedSchoolId=SchoolId AND VerifiedMimeType IS NOT NULL
       AND VerifiedMimeType='application/pdf' AND DATALENGTH(VerifiedMimeType)=15
       AND VerifiedMarkerRole IS NOT NULL AND VerifiedMarkerRole='topic-instruction-pdf' AND DATALENGTH(VerifiedMarkerRole)=21))
    AND ((LeaseToken IS NULL AND LeaseUntilUtc IS NULL) OR (LeaseToken IS NOT NULL AND LeaseToken<>'00000000-0000-0000-0000-000000000000'
         AND LeaseUntilUtc IS NOT NULL AND LeaseUntilUtc>=CreatedAtUtc))
    AND (AvailableAtUtc IS NULL OR AvailableAtUtc>=CreatedAtUtc)),
 CONSTRAINT CK_TopicPdf_Outcome CHECK(
    (State=0 AND CompletedAtUtc IS NULL AND AppliedAtUtc IS NULL AND AppliedVersion IS NULL AND AvailableAtUtc IS NOT NULL)
 OR (State=2 AND CompletedAtUtc IS NULL AND AppliedAtUtc IS NULL AND AppliedVersion IS NULL AND AvailableAtUtc IS NULL
        AND LeaseToken IS NULL AND LeaseUntilUtc IS NULL)
 OR (State=1 AND CompletedAtUtc IS NOT NULL AND AppliedAtUtc IS NOT NULL AND CompletedAtUtc=AppliedAtUtc
        AND VerifiedAtUtc IS NOT NULL AND AppliedAtUtc>=VerifiedAtUtc AND AppliedVersion IS NOT NULL AND AppliedVersion<>ExpectedVersion
        AND LeaseToken IS NULL AND LeaseUntilUtc IS NULL AND AvailableAtUtc IS NULL)
 OR (State=3 AND CompletedAtUtc IS NOT NULL AND CompletedAtUtc>=CreatedAtUtc AND AppliedAtUtc IS NULL AND AppliedVersion IS NULL
        AND Attempts=0 AND AllocatedFileId IS NULL AND VerifiedAtUtc IS NULL AND Indeterminate=0
        AND LeaseToken IS NULL AND LeaseUntilUtc IS NULL AND AvailableAtUtc IS NULL)
 OR (State=4 AND CompletedAtUtc IS NOT NULL AND VerifiedAtUtc IS NOT NULL AND CompletedAtUtc>=VerifiedAtUtc
        AND AppliedAtUtc IS NULL AND AppliedVersion IS NULL AND Indeterminate=0
        AND LeaseToken IS NULL AND LeaseUntilUtc IS NULL AND AvailableAtUtc IS NULL))
);
CREATE UNIQUE INDEX UX_TopicPdf_Active ON dbo.PracticeTopicPdfIntents(TopicId) WHERE CompletedAtUtc IS NULL;
CREATE UNIQUE INDEX UX_TopicPdf_Allocated ON dbo.PracticeTopicPdfIntents(AllocatedFileId) WHERE AllocatedFileId IS NOT NULL;
CREATE INDEX IX_TopicPdf_Due ON dbo.PracticeTopicPdfIntents(State,AvailableAtUtc,LeaseUntilUtc);
");
            Sql(@"
CREATE TRIGGER dbo.TR_TopicPdf_Account ON dbo.PracticeTopicPdfIntents AFTER INSERT,UPDATE,DELETE
AS
BEGIN
 SET NOCOUNT ON;
 -- A newly admitted row has no fabricated remote/terminal effect.
 IF EXISTS (SELECT 1 FROM inserted i LEFT JOIN deleted d ON d.RequestId=i.RequestId WHERE d.RequestId IS NULL
    AND (i.State<>0 OR i.Attempts<>0 OR i.FolderId IS NOT NULL OR i.AllocatedFileId IS NOT NULL
         OR i.LeaseToken IS NOT NULL OR i.VerifiedAtUtc IS NOT NULL))
    THROW 51033, 'Topic PDF admission must start without remote effects.', 1;
 -- History cannot be deleted or rekeyed. Activation/archival would require a later reviewed migration.
 IF EXISTS (SELECT 1 FROM deleted d LEFT JOIN inserted i ON i.RequestId=d.RequestId WHERE i.RequestId IS NULL)
    THROW 51032, 'Topic PDF history cannot be deleted or rekeyed.', 1;
 IF EXISTS(SELECT 1 FROM deleted d JOIN inserted i ON i.RequestId=d.RequestId
   WHERE d.CompletedAtUtc IS NOT NULL OR EXISTS (
     SELECT d.RequestId,
             d.TopicId,
             d.SchoolId,
             d.SubjectId,
             d.ActorId,
             d.ActorSchoolId,
             d.ActorRole,
             d.ExpectedVersion,
             d.PriorGrade,
             d.PriorAppType,
             DATALENGTH(d.PriorTitle),
             CONVERT(varbinary(max),d.PriorTitle),
             DATALENGTH(d.PriorInstructionsHtml),
             CONVERT(varbinary(max),d.PriorInstructionsHtml),
             DATALENGTH(d.PriorInstructionFileId),
             CONVERT(varbinary(max),d.PriorInstructionFileId),
             DATALENGTH(d.PriorInstructionFileName),
             CONVERT(varbinary(max),d.PriorInstructionFileName),
             DATALENGTH(d.PriorTemplateFileId),
             CONVERT(varbinary(max),d.PriorTemplateFileId),
             DATALENGTH(d.PriorUploadedTemplateName),
             CONVERT(varbinary(max),d.PriorUploadedTemplateName),
             d.PriorDurationMinutes,
             d.PriorIsPublished,
             d.PriorCreatedByUserId,
             d.PriorCreatedAt,
             d.RequestedGrade,
             DATALENGTH(d.RequestedTitle),
             CONVERT(varbinary(max),d.RequestedTitle),
             d.RequestedDurationMinutes,
             DATALENGTH(d.RequestedInstructionsHtml),
             CONVERT(varbinary(max),d.RequestedInstructionsHtml),
             DATALENGTH(d.RequestedPdfName),
             CONVERT(varbinary(max),d.RequestedPdfName),
             d.PayloadLength,
             d.PayloadSha256,
             d.CreatedAtUtc
     EXCEPT
     SELECT i.RequestId,
             i.TopicId,
             i.SchoolId,
             i.SubjectId,
             i.ActorId,
             i.ActorSchoolId,
             i.ActorRole,
             i.ExpectedVersion,
             i.PriorGrade,
             i.PriorAppType,
             DATALENGTH(i.PriorTitle),
             CONVERT(varbinary(max),i.PriorTitle),
             DATALENGTH(i.PriorInstructionsHtml),
             CONVERT(varbinary(max),i.PriorInstructionsHtml),
             DATALENGTH(i.PriorInstructionFileId),
             CONVERT(varbinary(max),i.PriorInstructionFileId),
             DATALENGTH(i.PriorInstructionFileName),
             CONVERT(varbinary(max),i.PriorInstructionFileName),
             DATALENGTH(i.PriorTemplateFileId),
             CONVERT(varbinary(max),i.PriorTemplateFileId),
             DATALENGTH(i.PriorUploadedTemplateName),
             CONVERT(varbinary(max),i.PriorUploadedTemplateName),
             i.PriorDurationMinutes,
             i.PriorIsPublished,
             i.PriorCreatedByUserId,
             i.PriorCreatedAt,
             i.RequestedGrade,
             DATALENGTH(i.RequestedTitle),
             CONVERT(varbinary(max),i.RequestedTitle),
             i.RequestedDurationMinutes,
             DATALENGTH(i.RequestedInstructionsHtml),
             CONVERT(varbinary(max),i.RequestedInstructionsHtml),
             DATALENGTH(i.RequestedPdfName),
             CONVERT(varbinary(max),i.RequestedPdfName),
             i.PayloadLength,
             i.PayloadSha256,
             i.CreatedAtUtc)
     OR (d.Payload IS NULL AND i.Payload IS NOT NULL)
     OR (d.Payload IS NOT NULL AND i.Payload IS NOT NULL AND
          (DATALENGTH(d.Payload)<>DATALENGTH(i.Payload) OR d.Payload<>i.Payload))
     OR (d.FolderId IS NOT NULL AND (i.FolderId IS NULL OR d.FolderId<>i.FolderId OR DATALENGTH(d.FolderId)<>DATALENGTH(i.FolderId)))
     OR (d.AllocatedFileId IS NOT NULL AND (i.AllocatedFileId IS NULL OR d.AllocatedFileId<>i.AllocatedFileId OR DATALENGTH(d.AllocatedFileId)<>DATALENGTH(i.AllocatedFileId)))
     OR (d.Attempts=0 AND i.Attempts>0 AND (d.AllocatedFileId IS NULL OR i.ObservedAtUtc IS NOT NULL
          OR i.VerifiedAtUtc IS NOT NULL OR i.CompletedAtUtc IS NOT NULL OR i.LeaseToken IS NULL))
     OR i.Attempts<d.Attempts OR (d.AttemptStartedAtUtc IS NOT NULL AND
          (i.AttemptStartedAtUtc IS NULL OR d.AttemptStartedAtUtc<>i.AttemptStartedAtUtc))
     OR (d.ObservedAtUtc IS NOT NULL AND (i.ObservedAtUtc IS NULL OR i.ObservedAtUtc<d.ObservedAtUtc))
     OR (d.VerifiedAtUtc IS NOT NULL AND (i.VerifiedAtUtc IS NULL OR i.VerifiedAtUtc<d.VerifiedAtUtc))
     OR (d.Indeterminate=1 AND i.Indeterminate=0))
    THROW 51033, 'Topic PDF immutable request or durable proof changed.', 1;
 -- A single row serializes aggregate reservations. All deltas are signed BIGINT and
 -- computed from the actual inserted/deleted sets (including simultaneous multirow writes).
 DECLARE @rows bigint=0,@active bigint=0,@bytes bigint=0,@potential bigint=0,@potentialBytes bigint=0;
 SELECT @rows=COUNT_BIG(*),@active=COALESCE(SUM(CONVERT(bigint,CASE WHEN CompletedAtUtc IS NULL THEN 1 ELSE 0 END)),0),
   @bytes=COALESCE(SUM(StoredBytes),0),@potential=COALESCE(SUM(CONVERT(bigint,CASE WHEN State IN(0,2,4) THEN 1 ELSE 0 END)),0),
   @potentialBytes=COALESCE(SUM(CONVERT(bigint,CASE WHEN State IN(0,2,4) THEN PayloadLength ELSE 0 END)),0) FROM inserted;
 SELECT @rows=@rows-COUNT_BIG(*),@active=@active-COALESCE(SUM(CONVERT(bigint,CASE WHEN CompletedAtUtc IS NULL THEN 1 ELSE 0 END)),0),
   @bytes=@bytes-COALESCE(SUM(StoredBytes),0),@potential=@potential-COALESCE(SUM(CONVERT(bigint,CASE WHEN State IN(0,2,4) THEN 1 ELSE 0 END)),0),
   @potentialBytes=@potentialBytes-COALESCE(SUM(CONVERT(bigint,CASE WHEN State IN(0,2,4) THEN PayloadLength ELSE 0 END)),0) FROM deleted;
 UPDATE dbo.PracticeTopicPdfBudget SET [RowCount]=[RowCount]+@rows,ActiveCount=ActiveCount+@active,StoredBytes=StoredBytes+@bytes,
     PotentialObjects=PotentialObjects+@potential,PotentialBytes=PotentialBytes+@potentialBytes WHERE Id=1;
 IF @@ROWCOUNT<>1 THROW 51034, 'Topic PDF reservation row missing.', 1;
END");
            Sql(@"
CREATE TRIGGER dbo.TR_TopicPdfBudget_NoDirectWrite ON dbo.PracticeTopicPdfBudget AFTER INSERT,UPDATE,DELETE
AS
BEGIN
 SET NOCOUNT ON;
 IF ISNULL(TRIGGER_NESTLEVEL(OBJECT_ID(N'dbo.TR_TopicPdf_Account'),'AFTER','DML'),0)=0
    THROW 51035, 'Topic PDF reservation may change only through exact ledger accounting.', 1;
END");
        }

        public override void Down()
        {
            Sql(RollbackGuardSql);
            Sql(@"DROP TRIGGER dbo.TR_TopicPdfBudget_NoDirectWrite;
DROP TRIGGER dbo.TR_TopicPdf_Account;
DROP TABLE dbo.PracticeTopicPdfIntents;
DROP TABLE dbo.PracticeTopicPdfBudget;
ALTER TABLE dbo.PracticeTopics DROP COLUMN AuthoringVersion;");
        }
    }
}
