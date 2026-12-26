// Integrated CI-only static EF migration script generator. Never Update or Seed.
using System;
using System.Data.SqlClient;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.Entity.Migrations.Infrastructure;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

internal static class G1RouteSchemaScripts
{
    private static string HashFile(string path)
    {
        using (var sha = SHA256.Create())
        using (var stream = File.OpenRead(path))
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
    }
    private static bool IsHex(string value, int length)
    {
        return value != null && value.Length == length && Regex.IsMatch(value, @"\A[a-f0-9]+\z");
    }
    private static string UnderRunnerTemp(string path)
    {
        if (!Path.IsPathRooted(path)) throw new InvalidOperationException("Absolute CI path required.");
        var canonical = Path.GetFullPath(path);
        var root = Path.GetFullPath(Environment.GetEnvironmentVariable("RUNNER_TEMP")).TrimEnd('\\') + "\\";
        if (!canonical.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only private CI temporary files.");
        return canonical;
    }
    internal static int Main(string[] args)
    {
        try
        {
            // source SHA, exact DLL SHA, approved migration ID file and SHA, new output path.
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
                Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "nakteachertranthuan-hash/itexam-new" ||
                Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/refactor/technical-audit-next-integrated" ||
                args.Length != 5 || !IsHex(args[0],40) || args[0] != Environment.GetEnvironmentVariable("GITHUB_SHA") ||
                !IsHex(args[1],64) || !IsHex(args[3],64))
                throw new InvalidOperationException("Unapproved integrated source.");
            string idsPath = UnderRunnerTemp(args[2]);
            string output = UnderRunnerTemp(args[4]);
            if (Directory.Exists(output) || !File.Exists(idsPath) || new FileInfo(idsPath).Length > 32768 ||
                HashFile(idsPath) != args[3])
                throw new InvalidOperationException("Exact ID manifest/output refused.");
            string[] expected = File.ReadAllLines(idsPath, Encoding.UTF8);
            if (expected.Length < 43 || expected.Length > 128 ||
                expected.Any(id => !Regex.IsMatch(id, @"\A[0-9]{15}_[A-Za-z0-9_]+\z")) ||
                !expected.SequenceEqual(expected.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal)) ||
                !expected.Contains("202612260815000_AddLocalLoginThrottle"))
                throw new InvalidOperationException("Exact G1+ ID set is not reviewed.");
            string assemblyPath = UnderRunnerTemp(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"itexam-v2.dll"));
            if (HashFile(assemblyPath) != args[1]) throw new InvalidOperationException("DLL SHA mismatch.");
            string connection = Environment.GetEnvironmentVariable("ITEXAM_MIGRATION_TEST_SQL");
            var local = new SqlConnectionStringBuilder(connection);
            if (!String.Equals(local.DataSource, @"(localdb)\ITExam_CI", StringComparison.OrdinalIgnoreCase) ||
                !local.IntegratedSecurity || !Regex.IsMatch(local.InitialCatalog, @"\AITExam_Migration_[A-Za-z0-9_]+\z") ||
                !String.IsNullOrEmpty(local.AttachDBFilename) || !String.IsNullOrEmpty(local.FailoverPartner) ||
                !String.IsNullOrEmpty(local.UserID) || !String.IsNullOrEmpty(local.Password))
                throw new InvalidOperationException("Only disposable CI LocalDB schema scripting.");
            var runtime = Assembly.LoadFrom(assemblyPath);
            var config = (DbMigrationsConfiguration)Activator.CreateInstance(runtime.GetType("itexam_v2.Migrations.Configuration", true), true);
            config.AutomaticMigrationsEnabled = false;
            config.TargetDatabase = new DbConnectionInfo(local.ConnectionString, "System.Data.SqlClient");
            var migrator = new DbMigrator(config);
            string[] ids = migrator.GetLocalMigrations().OrderBy(id => id, StringComparer.Ordinal).ToArray();
            if (!ids.SequenceEqual(expected, StringComparer.Ordinal))
                throw new InvalidOperationException("Exact DLL local EF migration IDs differ from approved manifest.");
            var script = new MigratorScriptingDecorator(migrator).ScriptUpdate(DbMigrator.InitialDatabase, ids[ids.Length-1]);
            if (String.IsNullOrWhiteSpace(script) || !script.Contains("LocalLoginThrottleBuckets") || ids.Any(id => !script.Contains(id)))
                throw new InvalidOperationException("Missing expected static SQL.");
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output,"full-schema-REVIEW-ONLY.sql"), script, new UTF8Encoding(false));
            File.WriteAllLines(Path.Combine(output,"migration-ids.txt"), ids, new UTF8Encoding(false));
            Console.WriteLine("Generated exact " + ids.Length + " migration IDs and review-only SQL; no Update/Seed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("G1 static SQL generation refused: " + ex.GetType().Name);
            return 1;
        }
    }
}
