using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    public partial class AddPracticeGradeIntents : DbMigration
    {
        // Shared with the native rollback-only shape fixture; this exact predicate
        // is the first SQL executed by Down. Existing pause/submit receipts remain.
        internal const string RollbackGuardSql = @"
IF EXISTS (SELECT 1 FROM dbo.PracticeClosureIntents WHERE Operation=3 OR RequiresRemote<>1 OR
    ExpectedGradeRevision IS NOT NULL OR AppliedGradeRevision IS NOT NULL OR RequestedScore IS NOT NULL OR
    RequestedFeedback IS NOT NULL OR ExpectedScore IS NOT NULL OR ExpectedFeedback IS NOT NULL OR ExpectedGradedByUserId IS NOT NULL)
 OR EXISTS (SELECT 1 FROM dbo.StudentPractices WHERE GradeRevision<>0)
    THROW 51024, 'Reconcile grade intents and revision receipts before rolling back.', 1;
";

        public override void Up()
        {
            // Schema preparation ONLY. The original operation 1/2 CHECK remains
            // trusted, and independent dormant CHECKs prohibit Grade operation/revision
            // while the old worker still claims due rows. No Grade runtime activated.
            // Existing grade timestamps/values are not rewritten; revision 0 is a version
            // baseline, not inferred grading. All lifecycle instants are existing UTC.
            Sql(@"
ALTER TABLE dbo.StudentPractices ADD GradeRevision bigint NOT NULL
    CONSTRAINT DF_StudentPractice_GradeRevision DEFAULT(0) WITH VALUES;
");
            Sql(@"
ALTER TABLE dbo.StudentPractices WITH CHECK ADD
 CONSTRAINT CK_StudentPractice_GradeRevision CHECK (GradeRevision>=0),
 CONSTRAINT CK_StudentPractice_GradeRevisionDormant CHECK (GradeRevision=0);

");
            Sql(@"
ALTER TABLE dbo.PracticeClosureIntents ADD
 RequiresRemote bit NOT NULL CONSTRAINT DF_ClosureIntent_RequiresRemote DEFAULT(1) WITH VALUES;
");
            Sql(@"
ALTER TABLE dbo.PracticeClosureIntents ADD
 ExpectedGradeRevision bigint NULL,
 AppliedGradeRevision bigint NULL,
 RequestedScore decimal(4,2) NULL,
 RequestedFeedback nvarchar(1000) COLLATE Latin1_General_100_BIN2 NULL,
 ExpectedScore decimal(4,2) NULL,
 ExpectedFeedback nvarchar(1000) COLLATE Latin1_General_100_BIN2 NULL,
 ExpectedGradedByUserId int NULL;

");
            Sql(@"
-- Retain CK_ClosureIntent_Operation (IN (1,2)) as well as the explicit
-- activation-specific barrier. No grade row can be claimed or replayed.
ALTER TABLE dbo.PracticeClosureIntents WITH CHECK ADD
 CONSTRAINT CK_ClosureIntent_GradeDormant CHECK (Operation<>3),
 CONSTRAINT CK_ClosureIntent_GradePayload CHECK (
    (Operation IN (1,2) AND RequiresRemote=1
     AND ExpectedGradeRevision IS NULL AND AppliedGradeRevision IS NULL
     AND RequestedScore IS NULL AND RequestedFeedback IS NULL AND ExpectedScore IS NULL
     AND ExpectedFeedback IS NULL AND ExpectedGradedByUserId IS NULL)
    OR
    (Operation=3 AND RequestId<>'00000000-0000-0000-0000-000000000000'
     AND (OpenGeneration IS NULL OR OpenGeneration<>'00000000-0000-0000-0000-000000000000')
     AND RequestedSubmit=0 AND ActorRole=2 AND ActorId>0 AND PracticeId>0
     AND StudentId>0 AND SchoolId>0 AND TopicId>0 AND SubjectId>0
     AND ActorSchoolId IS NOT NULL AND ActorSchoolId=SchoolId
     AND (ClassId IS NULL OR ClassId>0) AND (ActorClassId IS NULL OR ActorClassId>0)
     AND AppType IN(1,2,3,4) AND StorageVersion IN(1,2)
     AND ExpectedStatus IN(1,2,3,4) AND ExpectedAccessMode IN(0,1,2,3)
     AND ExpectedGradeRevision IS NOT NULL AND ExpectedGradeRevision>=0
     AND ExpectedGradeRevision<9223372036854775807
     AND (RequestedScore IS NULL OR RequestedScore BETWEEN 0 AND 10)
     AND (RequestedFeedback IS NULL OR
          (DATALENGTH(RequestedFeedback)>0 AND DATALENGTH(RequestedFeedback)=DATALENGTH(LTRIM(RTRIM(RequestedFeedback)))))
     AND (ExpectedGradedByUserId IS NULL OR ExpectedGradedByUserId>0)
     AND (RequiresRemote=0 OR
          ((AppType=4 AND DrawingFileId IS NOT NULL AND LEN(DrawingFileId)>0) OR
           (AppType IN(1,2,3) AND CloudFileId IS NOT NULL AND LEN(CloudFileId)>0
            AND PermissionId IS NOT NULL AND DATALENGTH(PermissionId)>4
            AND LEFT(PermissionId,2) COLLATE Latin1_General_100_BIN2=N'u:')))
    )
 );
");
            Sql(@"
-- Original pause/submit outcome expression reproduced exactly in its branch.
-- Future Grade SQL-only receipt is explicitly separate: no remote proof, lease
-- or attempt invented. Remote grade applied requires durable started+observed
-- and verified proof; exact live scope/revision/writer CAS is a future runtime gate.
ALTER TABLE dbo.PracticeClosureIntents DROP CONSTRAINT CK_ClosureIntent_Outcome;
");
            Sql(@"
ALTER TABLE dbo.PracticeClosureIntents WITH CHECK ADD CONSTRAINT CK_ClosureIntent_Outcome CHECK (
    (Operation IN(1,2) AND (
        (State IN(0,2) AND AppliedAtUtc IS NULL AND CompletedAtUtc IS NULL) OR
        (State=1 AND AppliedAtUtc IS NOT NULL AND CompletedAtUtc IS NOT NULL AND VerifiedAtUtc IS NOT NULL AND ObservedAtUtc IS NOT NULL) OR
        (State=3 AND AppliedAtUtc IS NULL AND CompletedAtUtc IS NOT NULL)))
    OR
    (Operation=3 AND (
        (State=1 AND AppliedAtUtc IS NOT NULL AND CompletedAtUtc IS NOT NULL
           AND AppliedGradeRevision IS NOT NULL
           AND CONVERT(decimal(20,0),AppliedGradeRevision)=CONVERT(decimal(20,0),ExpectedGradeRevision)+1
           AND LeaseToken IS NULL AND LeaseUntilUtc IS NULL AND AvailableAtUtc IS NULL
           AND ((RequiresRemote=1 AND Attempts>0 AND AttemptStartedAtUtc IS NOT NULL AND ObservedAtUtc IS NOT NULL AND VerifiedAtUtc IS NOT NULL)
             OR (RequiresRemote=0 AND Attempts=0 AND AttemptStartedAtUtc IS NULL AND ObservedAtUtc IS NULL
                 AND VerifiedAtUtc IS NULL AND Indeterminate=0)))
        OR
        (RequiresRemote=1 AND State IN(0,2) AND AppliedAtUtc IS NULL AND CompletedAtUtc IS NULL AND AppliedGradeRevision IS NULL
           AND (State=0 OR (LeaseToken IS NULL AND LeaseUntilUtc IS NULL AND AvailableAtUtc IS NULL)))
        OR
        (State=3 AND AppliedAtUtc IS NULL AND CompletedAtUtc IS NOT NULL AND AppliedGradeRevision IS NULL
           AND LeaseToken IS NULL AND LeaseUntilUtc IS NULL AND AvailableAtUtc IS NULL
           AND Indeterminate=0 AND AttemptStartedAtUtc IS NULL AND ObservedAtUtc IS NULL AND VerifiedAtUtc IS NULL
           AND (RequiresRemote=1 OR Attempts=0))
    ))
);
-- Existing UX_ClosureIntent_ActivePractice is untouched: the same exact
-- filtered PracticeId index is the sole active intent fence.
");
        }

        public override void Down()
        {
            Sql(RollbackGuardSql + @"
ALTER TABLE dbo.PracticeClosureIntents DROP CONSTRAINT CK_ClosureIntent_Outcome;
ALTER TABLE dbo.PracticeClosureIntents WITH CHECK ADD CONSTRAINT CK_ClosureIntent_Outcome CHECK (
    (State IN (0,2) AND AppliedAtUtc IS NULL AND CompletedAtUtc IS NULL) OR
    (State=1 AND AppliedAtUtc IS NOT NULL AND CompletedAtUtc IS NOT NULL AND VerifiedAtUtc IS NOT NULL AND ObservedAtUtc IS NOT NULL) OR
    (State=3 AND AppliedAtUtc IS NULL AND CompletedAtUtc IS NOT NULL));
ALTER TABLE dbo.PracticeClosureIntents DROP CONSTRAINT CK_ClosureIntent_GradePayload, CK_ClosureIntent_GradeDormant,
 DF_ClosureIntent_RequiresRemote;
ALTER TABLE dbo.PracticeClosureIntents DROP COLUMN RequiresRemote,ExpectedGradeRevision,AppliedGradeRevision,
 RequestedScore,RequestedFeedback,ExpectedScore,ExpectedFeedback,ExpectedGradedByUserId;
ALTER TABLE dbo.StudentPractices DROP CONSTRAINT CK_StudentPractice_GradeRevision,CK_StudentPractice_GradeRevisionDormant,
 DF_StudentPractice_GradeRevision;
ALTER TABLE dbo.StudentPractices DROP COLUMN GradeRevision;
");
        }
    }
}
