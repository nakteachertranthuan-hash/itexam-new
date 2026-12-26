using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Infrastructure.Interception;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    [NonParallelizable]
    public sealed class IdentityIndexLabTests
    {
        [Test]
        public void ComputedLowerIndexExperimentAndGuardedInventoryOnPrivateClone()
        {
            var configured = Environment.GetEnvironmentVariable("ITEXAM_PRESENCE_TEST_SQL");
            Assert.That(configured, Is.Not.Null.And.Not.Empty);
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_Presence_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);
            string suffix = sql.InitialCatalog.Substring("ITExam_Presence_".Length);
            Assert.That(suffix, Does.Match(@"^[0-9_]+$"));
            sql.InitialCatalog = "ITExam_IdentityAudit_" + suffix;
            string cs = sql.ConnectionString;

            new DbMigrator(new Configuration
            { TargetDatabase = new DbConnectionInfo(cs, "System.Data.SqlClient") }).Update();
            using (var cn = new SqlConnection(cs))
            {
                cn.Open();
                Assert.That(Scalar(cn, "SELECT DB_NAME()"), Is.EqualTo(sql.InitialCatalog));
                TestContext.Progress.WriteLine("Local clone transport=" + Convert.ToString(Scalar(cn,
                    "SELECT CONNECTIONPROPERTY('net_transport')")) + ", IsLocalDB=" +
                    Convert.ToString(Scalar(cn, "SELECT SERVERPROPERTY('IsLocalDB')")));
                Assert.That(Scalar(cn, "SELECT COUNT(*) FROM dbo.Users WHERE Username LIKE 'Lab.G3.%'"), Is.EqualTo(0));
                Execute(cn, "ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 130;");
                Execute(cn, @"INSERT dbo.Users (Username,Email,FullName,Role,SecurityStamp,IsActive,CreatedAt,GoogleLinkPromptHandled)
                    SELECT N'Lab.G3.'+RIGHT('0000'+CONVERT(varchar(5),n),4),
                        N'Lab.G3.'+RIGHT('0000'+CONVERT(varchar(5),n),4)+N'@example.test',
                        N'Synthetic fixture',3,REPLACE(CONVERT(varchar(36),NEWID()),'-',''),1,GETUTCDATE(),0
                    FROM (SELECT TOP(4096) ROW_NUMBER() OVER(ORDER BY(SELECT NULL)) n
                          FROM sys.all_objects a CROSS JOIN sys.all_objects b) source;
                    INSERT dbo.Users(Username,Email,FullName,Role,SecurityStamp,IsActive,CreatedAt,GoogleLinkPromptHandled)
                    VALUES(N'Lab.G3.Collision@example.test',N'Lab.G3.Other@example.test',N'Synthetic',3,
                        REPLACE(CONVERT(varchar(36),NEWID()),'-',''),1,GETUTCDATE(),0),
                          (N'Lab.G3.Collision',N'Lab.G3.Collision@example.test',N'Synthetic',3,
                        REPLACE(CONVERT(varchar(36),NEWID()),'-',''),1,GETUTCDATE(),0);");
                Assert.That(Scalar(cn, "SELECT COUNT(*) FROM dbo.Users WHERE Username LIKE 'Lab.G3.%'"), Is.EqualTo(4098));
                int baselineRows = Convert.ToInt32(Scalar(cn, "SELECT COUNT(*) FROM dbo.Users"));
                int baselineIndexes = Convert.ToInt32(Scalar(cn, "SELECT COUNT(*) FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.Users') AND index_id>0"));
                VerifyGuardedInventory(cn, sql.InitialCatalog, baselineRows);

                var query = CaptureEfLookup(cs);
                Measurement before;
                using (var planCn = new SqlConnection(cs))
                { planCn.Open(); before = MeasureEfPlan(planCn, query); }
                MeasureDml(cs, "before-computed-indexes");

                try
                {
                    // These are lab-only, non-unique indexes. No application model
                    // or EF migration is created. Keep existing column collation.
                    Execute(cn, @"SET ANSI_NULLS ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON;
                        SET ARITHABORT ON; SET CONCAT_NULL_YIELDS_NULL ON; SET QUOTED_IDENTIFIER ON;
                        SET NUMERIC_ROUNDABORT OFF;
                        ALTER TABLE dbo.Users ADD UsernameAuditFold AS LOWER(Username) PERSISTED,
                            EmailAuditFold AS LOWER(Email) PERSISTED;
                        CREATE INDEX IX_QA_UsernameAuditFold ON dbo.Users(UsernameAuditFold);
                        CREATE INDEX IX_QA_EmailAuditFold ON dbo.Users(EmailAuditFold);");
                    Assert.That(Scalar(cn, "SELECT COUNT(*) FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.Users') AND index_id>0"),
                        Is.EqualTo(baselineIndexes + 2));
                    Measurement after;
                    using (var planCn = new SqlConnection(cs))
                    { planCn.Open(); after = MeasureEfPlan(planCn, query); }
                    Assert.That(after.Id, Is.EqualTo(before.Id), "exact EF lookup result preserved");
                    TestContext.Progress.WriteLine("compat130 exact EF LOWER/OR plan: before reads=" + before.Reads +
                        " ops=" + before.Ops + "; computed non-unique indexes reads=" + after.Reads + " ops=" + after.Ops +
                        "; same synthetic matched row=true");
                    Assert.That(after.Reads, Is.LessThan(before.Reads),
                        "candidate must demonstrate lower actual reads for this synthetic fixture");
                    // EF opens its own ordinary ADO.NET connection without setting
                    // computed-index-required options. If target options were
                    // incompatible, real insert/update/delete or bulk copy fails here.
                    MeasureDml(cs, "with-computed-indexes");
                    VerifyGuardedInventory(cn, sql.InitialCatalog, baselineRows);
                }
                finally
                {
                    Execute(cn, @"IF EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.Users') AND name='IX_QA_UsernameAuditFold')
                            DROP INDEX IX_QA_UsernameAuditFold ON dbo.Users;
                        IF EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.Users') AND name='IX_QA_EmailAuditFold')
                            DROP INDEX IX_QA_EmailAuditFold ON dbo.Users;
                        IF COL_LENGTH('dbo.Users','UsernameAuditFold') IS NOT NULL ALTER TABLE dbo.Users DROP COLUMN UsernameAuditFold;
                        IF COL_LENGTH('dbo.Users','EmailAuditFold') IS NOT NULL ALTER TABLE dbo.Users DROP COLUMN EmailAuditFold;");
                }
                Assert.That(Scalar(cn, "SELECT COUNT(*) FROM dbo.Users"), Is.EqualTo(baselineRows));
                Assert.That(Scalar(cn, "SELECT COUNT(*) FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.Users') AND index_id>0"),
                    Is.EqualTo(baselineIndexes));
                Assert.That(Scalar(cn, "SELECT CASE WHEN COL_LENGTH('dbo.Users','UsernameAuditFold') IS NULL AND COL_LENGTH('dbo.Users','EmailAuditFold') IS NULL THEN 1 ELSE 0 END"), Is.EqualTo(1));
                VerifyCaseSensitiveCounterexample(cn);
            }
        }

        private static void VerifyCaseSensitiveCounterexample(SqlConnection cn)
        {
            try
            {
                Execute(cn, @"CREATE TABLE dbo.IdentityAuditCaseFixture (Id int NOT NULL PRIMARY KEY,
                    Username nvarchar(100) COLLATE Latin1_General_100_CS_AS NOT NULL,
                    Email nvarchar(150) COLLATE Latin1_General_100_CS_AS NOT NULL);
                    INSERT dbo.IdentityAuditCaseFixture VALUES(1,N'MixedCase',N'MixedCase@example.test');");
                Assert.That(Scalar(cn, "SELECT COUNT(*) FROM dbo.IdentityAuditCaseFixture WHERE LOWER(Username)=N'mixedcase'"), Is.EqualTo(1));
                Assert.That(Scalar(cn, "SELECT COUNT(*) FROM dbo.IdentityAuditCaseFixture WHERE Username=N'mixedcase'"), Is.EqualTo(0));
                TestContext.Progress.WriteLine("Case-sensitive counterexample: existing LOWER matches, direct equality misses. Do not ship collation-blind replacement.");
            }
            finally { Execute(cn, "IF OBJECT_ID('dbo.IdentityAuditCaseFixture','U') IS NOT NULL DROP TABLE dbo.IdentityAuditCaseFixture;"); }
        }

        private static void VerifyGuardedInventory(SqlConnection cn, string catalog, int expectedRows)
        {
            string file = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..",
                "tools", "Measure-IdentityLookupInventory.sql"));
            string template = File.ReadAllText(file);
            Assert.That(Assert.Throws<SqlException>(() => Execute(cn, template)).Number, Is.EqualTo(51070));
            string login = Convert.ToString(Scalar(cn, "SELECT ORIGINAL_LOGIN()"));
            string server = Convert.ToString(Scalar(cn, "SELECT CONVERT(sysname,SERVERPROPERTY('ServerName'))"));
            string marker = "IdentityAudit-" + Guid.NewGuid().ToString("N");
            string script = Fill(template, catalog, login, server, marker);
            Assert.That(Assert.Throws<SqlException>(() => Execute(cn, Fill(template, catalog + "wrong", login, server, marker))).Number,
                Is.EqualTo(51071));
            Assert.That(Assert.Throws<SqlException>(() => Execute(cn, Fill(template, catalog, login + "wrong", server, marker))).Number,
                Is.EqualTo(51072));
            Assert.That(Assert.Throws<SqlException>(() => Execute(cn, Fill(template, catalog, login, server + "wrong", marker))).Number,
                Is.EqualTo(51073));
            Assert.That(Assert.Throws<SqlException>(() => Execute(cn, script)).Number, Is.EqualTo(51074));
            using (var set = cn.CreateCommand())
            {
                set.CommandText = "EXEC sys.sp_set_session_context @key=N'ITExam.IdentityAudit.Clone', @value=@marker";
                set.Parameters.AddWithValue("@marker", marker);
                set.ExecuteNonQuery();
            }
            try
            {
                using (var command = cn.CreateCommand())
                {
                    command.CommandText = script;
                    using (var reader = command.ExecuteReader())
                    {
                        Assert.That(reader.Read(), Is.True);
                        Assert.That(Convert.ToInt32(reader["CompatibilityLevel"]), Is.EqualTo(130));
                        Assert.That(reader.NextResult() && reader.Read(), Is.True);
                        Assert.That(reader.GetInt64(reader.GetOrdinal("UserRowCount")), Is.EqualTo(expectedRows));
                        Assert.That(reader.NextResult() && reader.Read(), Is.True);
                        Assert.That(reader.GetInt64(reader.GetOrdinal("UsernameFoldDuplicateGroups")), Is.Zero);
                        Assert.That(reader.NextResult() && reader.Read(), Is.True);
                        Assert.That(reader.GetInt64(reader.GetOrdinal("EmailFoldDuplicateGroups")), Is.Zero);
                        Assert.That(reader.NextResult() && reader.Read(), Is.True);
                        Assert.That(Convert.ToDecimal(reader["CrossAccountAliasPairs"]), Is.EqualTo(1m));
                        Assert.That(reader.NextResult(), Is.True);
                        Assert.That(reader.GetName(0), Is.EqualTo("IndexName"));
                        while (reader.Read()) { }
                        Assert.That(reader.NextResult(), Is.False);
                    }
                }
            }
            finally { Execute(cn, "EXEC sys.sp_set_session_context @key=N'ITExam.IdentityAudit.Clone', @value=NULL;"); }
            TestContext.Progress.WriteLine("Guarded inventory: default/wrong catalog/principal/server/marker denied, six aggregate/metadata results verified, cross-account alias pairs=1.");
        }

        private static string Fill(string script, string catalog, string login, string server, string marker) =>
            script.Replace("__EXPECTED_CLONE_CATALOG__", Escape(catalog))
                .Replace("__EXPECTED_ORIGINAL_LOGIN__", Escape(login))
                .Replace("__EXPECTED_LOCAL_SERVER__", Escape(server))
                .Replace("__EXPECTED_CLONE_TOKEN__", Escape(marker));
        private static string Escape(string value) => value.Replace("'", "''");

        private sealed class CapturedLookup : DbCommandInterceptor
        {
            public string Sql;
            public SqlParameter[] Parameters;
            public override void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> context)
            {
                if (command.CommandText.IndexOf("LOWER", StringComparison.OrdinalIgnoreCase) < 0 ||
                    command.CommandText.IndexOf("[dbo].[Users]", StringComparison.OrdinalIgnoreCase) < 0) return;
                Sql = command.CommandText;
                Parameters = command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone()).ToArray();
            }
        }

        private static CapturedLookup CaptureEfLookup(string cs)
        {
            var capture = new CapturedLookup();
            DbInterception.Add(capture);
            try
            {
                using (var db = Open(cs))
                {
                    string identifier = "lab.g3.4096";
                    var found = db.Users.AsNoTracking().Where(u => u.Username.ToLower() == identifier || u.Email.ToLower() == identifier)
                        .Select(u => new { u.Id, u.PasswordHash }).FirstOrDefault();
                    Assert.That(found, Is.Not.Null);
                    Assert.That(found.PasswordHash, Is.Null, "synthetic lookup rows have no credentials");
                }
            }
            finally { DbInterception.Remove(capture); }
            Assert.That(capture.Sql, Does.Contain("LOWER").IgnoreCase);
            Assert.That(capture.Parameters, Is.Not.Empty);
            return capture;
        }

        private sealed class Measurement
        {
            public int Id, Reads;
            public string Ops;
        }

        private static Measurement MeasureEfPlan(SqlConnection cn, CapturedLookup capture)
        {
            var messages = new List<string>();
            SqlInfoMessageEventHandler handler = (_, e) => messages.Add(e.Message);
            cn.InfoMessage += handler;
            try
            {
                var measurement = new Measurement();
                using (var query = cn.CreateCommand())
                {
                    query.CommandText = "SET STATISTICS IO ON; SET STATISTICS XML ON;" + capture.Sql +
                        "; SET STATISTICS XML OFF; SET STATISTICS IO OFF;";
                    foreach (var parameter in capture.Parameters) query.Parameters.Add((SqlParameter)((ICloneable)parameter).Clone());
                    using (var reader = query.ExecuteReader())
                    {
                        Assert.That(reader.Read(), Is.True);
                        measurement.Id = reader.GetInt32(reader.GetOrdinal("Id"));
                        while (reader.Read()) { }
                        Assert.That(reader.NextResult() && reader.Read(), Is.True);
                        string xml = string.Equals(reader.GetDataTypeName(0), "xml", StringComparison.OrdinalIgnoreCase)
                            ? reader.GetSqlXml(0).Value : Convert.ToString(reader.GetValue(0));
                        Assert.That(xml, Does.Contain("RunTimeCountersPerThread"));
                        measurement.Ops = string.Join(",", Regex.Matches(xml, "PhysicalOp=\"([^\"]+)\"")
                            .Cast<Match>().Select(x => x.Groups[1].Value).Distinct());
                        while (reader.NextResult()) { while (reader.Read()) { } }
                    }
                }
                measurement.Reads = Reads(messages);
                Assert.That(measurement.Reads, Is.GreaterThan(0));
                return measurement;
            }
            finally
            {
                cn.InfoMessage -= handler;
                Execute(cn, "SET STATISTICS XML OFF; SET STATISTICS IO OFF;");
            }
        }

        private static void MeasureDml(string cs, string label)
        {
            using (var db = Open(cs))
            {
                var cn = (SqlConnection)db.Database.Connection;
                cn.Open();
                var messages = new List<string>();
                SqlInfoMessageEventHandler handler = (_, e) => messages.Add(e.Message);
                cn.InfoMessage += handler;
                string prefix = "Lab.Write." + Guid.NewGuid().ToString("N") + ".";
                try
                {
                    string options = Convert.ToString(Scalar(cn, @"SELECT CONCAT('ARITHABORT=',CONVERT(int,SESSIONPROPERTY('ARITHABORT')),
                        ', ANSI_WARNINGS=',CONVERT(int,SESSIONPROPERTY('ANSI_WARNINGS')),', QUOTED_IDENTIFIER=',CONVERT(int,SESSIONPROPERTY('QUOTED_IDENTIFIER')),
                        ', NUMERIC_ROUNDABORT=',CONVERT(int,SESSIONPROPERTY('NUMERIC_ROUNDABORT')))"));
                    Execute(cn, "SET STATISTICS IO ON;");
                    var users = Enumerable.Range(0, 40).Select(i => new AppUser
                    {
                        Username = prefix+i, Email = prefix+i+"@example.test", FullName = "Synthetic writer",
                        Role = UserRole.Student, IsActive = true, CreatedAt = DateTime.Now
                    }).ToList();
                    var sw = Stopwatch.StartNew();
                    db.Users.AddRange(users);
                    db.SaveChanges();
                    long insert = sw.ElapsedMilliseconds;
                    sw.Restart();
                    foreach (var user in users)
                    { user.Username += ".updated"; user.Email = user.Username + "@example.test"; }
                    db.SaveChanges();
                    long update = sw.ElapsedMilliseconds;
                    sw.Restart();
                    db.Users.RemoveRange(users);
                    db.SaveChanges();
                    long delete = sw.ElapsedMilliseconds;

                    // Same native bulk copy transaction/options used by import;
                    // verify the ordinary connection still supports writes.
                    sw.Restart();
                    using (var rows = new DataTable())
                    {
                        rows.Columns.Add("Username",typeof(string)); rows.Columns.Add("Email",typeof(string));
                        rows.Columns.Add("FullName",typeof(string)); rows.Columns.Add("Role",typeof(int));
                        rows.Columns.Add("SecurityStamp",typeof(string)); rows.Columns.Add("IsActive",typeof(bool));
                        rows.Columns.Add("CreatedAt",typeof(DateTime)); rows.Columns.Add("GoogleLinkPromptHandled",typeof(bool));
                        for(int i=0;i<40;i++) rows.Rows.Add(prefix+"bulk."+i,prefix+"bulk."+i+"@example.test",
                            "Synthetic writer",(int)UserRole.Student,Guid.NewGuid().ToString("N"),true,DateTime.Now,false);
                        using (var tx = cn.BeginTransaction())
                        using (var bulk = new SqlBulkCopy(cn, SqlBulkCopyOptions.CheckConstraints | SqlBulkCopyOptions.FireTriggers |
                            SqlBulkCopyOptions.KeepNulls, tx))
                        {
                            bulk.DestinationTableName = "[dbo].[Users]";
                            foreach (DataColumn column in rows.Columns) bulk.ColumnMappings.Add(column.ColumnName,column.ColumnName);
                            bulk.WriteToServer(rows);
                            tx.Rollback();
                        }
                    }
                    long bulkMs = sw.ElapsedMilliseconds;
                    Execute(cn, "SET STATISTICS IO OFF;");
                    Assert.That(db.Users.Any(u => u.Username.StartsWith(prefix)), Is.False);
                    TestContext.Progress.WriteLine(label + " synthetic 40-row EF writes insert/update/delete-ms=" +
                        insert + "/" + update + "/" + delete + ", rollback bulk-ms=" + bulkMs +
                        ", approximate total logical reads=" + Reads(messages) + ", ordinary connection " + options);
                }
                finally
                {
                    cn.InfoMessage -= handler;
                    Execute(cn, "SET STATISTICS IO OFF;");
                }
            }
        }

        private static int Reads(IEnumerable<string> messages) => messages.SelectMany(message =>
            Regex.Matches(message, @"scan count\s+\d+,\s*logical reads\s+(\d+)", RegexOptions.IgnoreCase).Cast<Match>())
            .Sum(m => int.Parse(m.Groups[1].Value));

        private static ItExamDbContext Open(string cs)
        {
            var db = new ItExamDbContext();
            db.Database.Connection.ConnectionString = cs;
            return db;
        }
        private static object Scalar(SqlConnection cn, string sql)
        {
            using (var command = cn.CreateCommand()) { command.CommandText=sql; return command.ExecuteScalar(); }
        }
        private static void Execute(SqlConnection cn, string sql)
        {
            using (var command = cn.CreateCommand()) { command.CommandText=sql; command.ExecuteNonQuery(); }
        }
    }
}
