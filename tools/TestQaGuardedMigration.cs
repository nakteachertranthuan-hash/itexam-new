// CI-only test of the shipped QA 40->42 guarded SQL; never targets hosting.
using System;
using System.Data.SqlClient;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
internal static class TestQaGuardedMigration {
 const string Master=@"Data Source=(localdb)\ITExam_CI;Initial Catalog=master;Integrated Security=True;Pooling=False;Connect Timeout=10";
 const string Fixture=@"Data Source=(localdb)\ITExam_CI;Initial Catalog=nhtuymh5_test_ai;Integrated Security=True;Pooling=False;Connect Timeout=10";
 const string Source="202612140500420_AddVideoLessons";
 const string Context="itexam_v2.Migrations.Configuration";
 static void Sql(SqlConnection c,string text){using(var q=c.CreateCommand()){q.CommandText=text;q.CommandTimeout=120;q.ExecuteNonQuery();}}
 static long Count(SqlConnection c,string text){using(var q=c.CreateCommand()){q.CommandText=text;q.CommandTimeout=30;return Convert.ToInt64(q.ExecuteScalar());}}
 static void Check(bool value,string reason){if(!value)throw new InvalidOperationException(reason);}
 static int Main(string[] args){
  bool created=false;
  try {
   Check(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")=="true"&&Environment.GetEnvironmentVariable("GITHUB_REF")=="refs/heads/refactor/technical-audit-phase-1"&&args.Length==1,"CI-only fixture.");
   var guard=File.ReadAllText(args[0]);
   const string prodVersion="ISNULL(CAST(SERVERPROPERTY('ProductMajorVersion') AS int),-1) <> 13";
   const string testVersion="ISNULL(CAST(SERVERPROPERTY('ProductMajorVersion') AS int),-1) <> 15";
   Check(guard.IndexOf(prodVersion,StringComparison.Ordinal)>=0&&guard.IndexOf(prodVersion,StringComparison.Ordinal)==guard.LastIndexOf(prodVersion,StringComparison.Ordinal),"Expected unique production version check.");
   // The reviewed script keeps its catalog, history, transaction, data and Drive guards intact.
   string fixtureSql=guard.Replace(prodVersion,testVersion);
   using(var master=new SqlConnection(Master)){
    master.Open();
    Check(Count(master,"SELECT CASE WHEN CAST(SERVERPROPERTY('IsLocalDB') AS int)=1 AND DB_ID(N'nhtuymh5_test_ai') IS NULL THEN 1 ELSE 0 END")==1,"Expected private LocalDB and absent fixture.");
    Sql(master,"CREATE DATABASE [nhtuymh5_test_ai]");created=true;
    Sql(master,"ALTER DATABASE [nhtuymh5_test_ai] SET COMPATIBILITY_LEVEL=130");
   }
   var runtime=Assembly.LoadFrom(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"itexam-v2.dll"));
   var cfg=(DbMigrationsConfiguration)Activator.CreateInstance(runtime.GetType("itexam_v2.Migrations.Configuration",true),true);
   cfg.AutomaticMigrationsEnabled=false;cfg.TargetDatabase=new DbConnectionInfo(Fixture,"System.Data.SqlClient");
   // Actual EF6 migration execution is confined to the freshly-created private CI fixture.
   new DbMigrator(cfg).Update(Source);
   using(var db=new SqlConnection(Fixture)){
    db.Open();
    Check(Count(db,"SELECT COUNT_BIG(*) FROM dbo.__MigrationHistory WHERE ContextKey=N'"+Context+"'")==40,"Predecessor history count.");
    Check(Count(db,"SELECT COUNT_BIG(*) FROM sys.tables WHERE is_ms_shipped=0")==33,"EF predecessor table count.");
    Sql(db,"CREATE TABLE dbo.QaUnrelatedFixture (Id int NOT NULL PRIMARY KEY, Marker nvarchar(50) NOT NULL)");
    Sql(db,"INSERT dbo.QaUnrelatedFixture VALUES(1,N'untouched fixture')");
    Check(Count(db,"SELECT COUNT_BIG(*) FROM sys.tables WHERE is_ms_shipped=0")==34,"Observed QA-like table count.");
    long users=Count(db,"SELECT COUNT_BIG(*) FROM dbo.Users");
    Check(users==0||users==3,"Unexpected fixture seeding.");
    for(int i=(int)users;i<5;i++){
     string role=i==0?"2":"3"; // teacher then students; existing seed already includes teacher/student.
     Sql(db,"INSERT dbo.Users(Username,FullName,Email,Role,SecurityStamp,IsActive,CreatedAt) VALUES (N'guard-fixture-"+i+"',N'QA fixture',N'guard-"+i+"@example.invalid',"+role+",'guard-fixture-"+i+"',1,GETDATE())");
    }
    Sql(db,@"DECLARE @teacher int=(SELECT TOP(1) Id FROM dbo.Users WHERE Role=2 ORDER BY Id);
DECLARE @student int=(SELECT TOP(1) Id FROM dbo.Users WHERE Role=3 ORDER BY Id);
INSERT dbo.Exams(Grade,Title,DurationMinutes,MaxAttempts,ShuffleQuestions,ShuffleOptions,IsPublished,CreatedByUserId,CreatedAt) VALUES(6,N'guard-fixture-exam',10,2,0,0,1,@teacher,GETDATE());
DECLARE @exam int=SCOPE_IDENTITY();
INSERT dbo.ExamAttempts(ExamId,StudentId,AttemptNumber,StartTime,ExpiresAt,SubmitTime,TotalScore,Status)
VALUES(@exam,@student,1,GETDATE(),GETDATE(),GETDATE(),1,2),(@exam,@student,2,GETDATE(),GETDATE(),GETDATE(),2,3);
DECLARE @attempt int=(SELECT MIN(Id) FROM dbo.ExamAttempts WHERE ExamId=@exam);
INSERT dbo.Questions(Grade,QuestionType,Difficulty,ScoringRule,ContentHtml,OptionsJson,AnswerKeyJson,IsActive,CreatedByUserId,CreatedAt)
VALUES(6,1,2,1,N'<p>fixture</p>',N'{""options"":[]}',N'{""selectedId"":""A""}',1,@teacher,GETDATE());
DECLARE @question int=SCOPE_IDENTITY();
INSERT dbo.ExamAttemptAnswers(AttemptId,QuestionId,StudentAnswerJson,IsCorrect,EarnedScore,UpdatedAt) VALUES(@attempt,@question,N'{""selectedId"":""A""}',1,1,GETDATE());
INSERT dbo.StudentPractices(StudentId,PracticeTitle,AppType,CloudFileId,FileUrl,EmbedUrl,AccessMode,Status,CreatedAt)
VALUES(@student,N'guard-fixture-practice',4,'fixture-drive-id',N'https://example.invalid/file',N'https://example.invalid/embed',1,2,GETDATE());
INSERT dbo.PracticeDriveFolders(FolderKey,FolderId,CreatedAt) VALUES
('guard-f1','fake-folder-1',GETDATE()),('guard-f2','fake-folder-2',GETDATE()),('guard-f3','fake-folder-3',GETDATE()),('guard-f4','fake-folder-4',GETDATE());");
    Check(Count(db,"SELECT COUNT_BIG(*) FROM dbo.Users")==5&&Count(db,"SELECT COUNT_BIG(*) FROM dbo.ExamAttempts")==2&&Count(db,"SELECT COUNT_BIG(*) FROM dbo.StudentPractices")==1,"Expected QA-like data counts.");
    // Negative test: preflight must reject an active fixture, rollback and leave history/columns untouched.
    Sql(db,"UPDATE dbo.ExamAttempts SET Status=1 WHERE Id=(SELECT MIN(Id) FROM dbo.ExamAttempts)");
    bool refused=false;
    try {Sql(db,fixtureSql);}catch(SqlException ex){if(ex.Number!=50008)throw;refused=true;}
    Check(refused&&Count(db,"SELECT COUNT_BIG(*) FROM dbo.__MigrationHistory")==40&&Count(db,"SELECT CASE WHEN COL_LENGTH(N'dbo.Exams',N'AllowStudentViewResult') IS NULL THEN 1 ELSE 0 END")==1,"Guard should reject active fixture without changes.");
    Sql(db,"UPDATE dbo.ExamAttempts SET Status=2 WHERE Status=1");
    Sql(db,fixtureSql);
    Check(Count(db,"SELECT COUNT_BIG(*) FROM dbo.__MigrationHistory")==42,"42 migrations after guarded script.");
    using (var context=(DbContext)Activator.CreateInstance(runtime.GetType("itexam_v2.Data.ItExamDbContext",true))) {
      context.Database.Connection.ConnectionString=Fixture;
      Check(context.Database.CompatibleWithModel(true),"Original EF model metadata must match latest model.");
    }
    Check(Count(db,"SELECT COUNT_BIG(*) FROM dbo.ExamAttemptAnswers WHERE StudentAnswerJson=N'{\"selectedId\":\"A\"}' AND AnswerRevision=0 AND EarnedScore=1")==1,"Legacy answer payload/score/revision preserved.");
    Check(Count(db,"SELECT COUNT_BIG(*) FROM dbo.Exams WHERE Title=N'guard-fixture-exam' AND AllowStudentViewResult=1 AND EnableFocusMonitoring=0")==1,"Existing exam disclosure and focus defaults.");
    Check(Count(db,"SELECT COUNT_BIG(*) FROM dbo.ExamAttempts WHERE FocusMonitoringEnabled=0 AND Status=2")==1 && Count(db,"SELECT COUNT_BIG(*) FROM dbo.ExamAttempts WHERE FocusMonitoringEnabled=0 AND Status=3")==1,"Attempt states retained.");
    Check(Count(db,"SELECT COUNT_BIG(*) FROM dbo.StudentPractices WHERE PracticeTitle=N'guard-fixture-practice' AND Status=2 AND CloudFileId='fixture-drive-id' AND FileUrl=N'https://example.invalid/file'")==1,"Practice and Drive reference retained.");
    Check(Count(db,"SELECT COUNT_BIG(*) FROM dbo.PracticeDriveFolders WHERE FolderKey LIKE 'guard-f%' AND FolderId LIKE 'fake-folder-%'")==4,"Four mappings preserved.");
    Check(Count(db,"SELECT COUNT_BIG(*) FROM dbo.QaUnrelatedFixture WHERE Id=1 AND Marker=N'untouched fixture'")==1,"Extra table row preserved.");
    Sql(db,@"INSERT dbo.Exams(Grade,Title,DurationMinutes,MaxAttempts,ShuffleQuestions,ShuffleOptions,IsPublished,CreatedByUserId,CreatedAt)
SELECT 6,N'guard-new-exam',10,1,0,0,0,MIN(Id),GETDATE() FROM dbo.Users WHERE Role=2");
    Check(Count(db,"SELECT COUNT_BIG(*) FROM dbo.Exams WHERE Title=N'guard-new-exam' AND AllowStudentViewResult=0 AND EnableFocusMonitoring=0")==1,"New exam SQL defaults.");
   }
   Console.WriteLine("PASS: exact guarded 40->42 SQL on private LocalDB compatibility 130, version-only adapter; active-preflight rejection and populated row preservation verified.");
   return 0;
  }catch(Exception ex){Console.Error.WriteLine("Guarded fixture failed: "+ex.GetType().Name+": "+ex.Message);return 1;}
  finally {if(created){using(var master=new SqlConnection(Master)){master.Open();Check(Count(master,"SELECT CAST(SERVERPROPERTY('IsLocalDB') AS int)")==1,"Cleanup must be LocalDB.");Sql(master,"ALTER DATABASE [nhtuymh5_test_ai] SET SINGLE_USER WITH ROLLBACK IMMEDIATE");Sql(master,"DROP DATABASE [nhtuymh5_test_ai]");}}}
 }
}
