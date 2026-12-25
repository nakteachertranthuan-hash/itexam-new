using System;
using System.Data.SqlClient;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.Entity.Migrations.Infrastructure;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
internal static class QaMigrationScripts {
    const string Previous="202612240243030_AddExamFocusMonitoring";
    const string Latest="202612250000000_AddExamResultPolicyAndAnswerRevision";
    static int Main(string[] args) {
        try {
            if(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true"||
                Environment.GetEnvironmentVariable("GITHUB_REF")!="refs/heads/refactor/technical-audit-phase-1"||
                args.Length!=1||!Path.IsPathRooted(args[0]))throw new InvalidOperationException("CI-only generator.");
            string output=Path.GetFullPath(args[0]);string temp=Path.GetFullPath(Environment.GetEnvironmentVariable("RUNNER_TEMP")).TrimEnd('\\')+"\\";
            if(!output.StartsWith(temp,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Unsafe output directory.");
            var runtime=Assembly.LoadFrom(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"itexam-v2.dll"));
            var config=(DbMigrationsConfiguration)Activator.CreateInstance(runtime.GetType("itexam_v2.Migrations.Configuration",true),true);
            config.AutomaticMigrationsEnabled=false;
            var local=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ITEXAM_MIGRATION_TEST_SQL"));
            if(!String.Equals(local.DataSource,@"(localdb)\ITExam_CI",StringComparison.OrdinalIgnoreCase)||
                !local.IntegratedSecurity||!local.InitialCatalog.StartsWith("ITExam_Migration_",StringComparison.Ordinal)||
                !String.IsNullOrEmpty(local.AttachDBFilename)||!String.IsNullOrEmpty(local.FailoverPartner))
                throw new InvalidOperationException("Only disposable CI LocalDB is allowed.");
            config.TargetDatabase=new DbConnectionInfo(local.ConnectionString,"System.Data.SqlClient");
            var migrator=new DbMigrator(config);
            var ids=migrator.GetLocalMigrations().OrderBy(x=>x,StringComparer.Ordinal).ToArray();
            if(ids.Length<2||ids[ids.Length-1]!=Latest||ids[ids.Length-2]!=Previous)throw new InvalidOperationException("Unexpected migration IDs.");
            var scripting=new MigratorScriptingDecorator(migrator);
            // Explicit source/target; never invokes Update or Seed.
            string full=scripting.ScriptUpdate(DbMigrator.InitialDatabase,Latest);
            string incremental=scripting.ScriptUpdate(Previous,Latest);
            if(String.IsNullOrWhiteSpace(full)||String.IsNullOrWhiteSpace(incremental)||!full.Contains("ExamAttemptAnswers")||
                !incremental.Contains("AllowStudentViewResult")||!incremental.Contains("AnswerRevision"))throw new InvalidOperationException("Missing expected migration SQL.");
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output,"full-schema-REVIEW-ONLY.sql"),full,new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(output,"phase1-incremental-REVIEW-ONLY.sql"),incremental,new UTF8Encoding(false));
            File.WriteAllLines(Path.Combine(output,"migration-ids.txt"),ids,new UTF8Encoding(false));
            Console.WriteLine("Generated "+ids.Length+" migration IDs and review-only SQL; no Update or Seed called.");return 0;
        }catch(Exception ex){Console.Error.WriteLine("SQL generation stopped: "+ex.GetType().Name+": "+ex.Message);return 1;}
    }
}
