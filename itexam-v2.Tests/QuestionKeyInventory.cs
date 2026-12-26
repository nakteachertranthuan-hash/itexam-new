using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Globalization;
using itexam_v2.Common.Enums;
using itexam_v2.Services.Questions;

namespace itexam_v2.Tests
{
    /// <summary>
    /// Explicit read-only preflight on a restored, private LocalDB copy. No raw key, answer, question ID,
    /// user ID or connection string in output. No live hosting, SQL mutation or repair.
    /// </summary>
    internal static class QuestionKeyInventory
    {
        private const string Current = "active_question";
        private const string Pinned = "doing_pinned";
        private const string Legacy = "doing_legacy";

        internal static int Run()
        {
            try
            {
                string configured = Environment.GetEnvironmentVariable("ITEXAM_KEY_INVENTORY_SQL");
                string expected = Environment.GetEnvironmentVariable("ITEXAM_KEY_INVENTORY_CATALOG");
                if (string.IsNullOrWhiteSpace(configured) || string.IsNullOrWhiteSpace(expected))
                    throw new InvalidOperationException();
                var sql = new SqlConnectionStringBuilder(configured);
                if (!sql.IntegratedSecurity ||
                    (!string.Equals(sql.DataSource, @"(localdb)\ITExam_KeyInventory", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(sql.DataSource, @"(localdb)\ITExam_CI", StringComparison.OrdinalIgnoreCase)) ||
                    !expected.StartsWith("ITExam_KeyInventory_", StringComparison.Ordinal) ||
                    !string.Equals(sql.InitialCatalog, expected, StringComparison.Ordinal) ||
                    !string.IsNullOrEmpty(sql.AttachDBFilename) || !string.IsNullOrEmpty(sql.FailoverPartner) ||
                    !string.IsNullOrEmpty(sql.UserID) || !string.IsNullOrEmpty(sql.Password))
                    throw new InvalidOperationException();
                var counts = new SortedDictionary<string, long[]>(StringComparer.Ordinal);
                using (var conn = new SqlConnection(sql.ConnectionString))
                {
                    conn.Open();
                    using (var guard = conn.CreateCommand())
                    {
                        guard.CommandText = "SELECT DB_NAME()";
                        if (!string.Equals((string)guard.ExecuteScalar(), expected, StringComparison.Ordinal))
                            throw new InvalidOperationException();
                    }
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 90;
                        cmd.CommandText = @"SELECT CAST(1 AS int), QuestionType, OptionsJson, AnswerKeyJson
FROM dbo.Questions WHERE IsActive = 1
UNION ALL
SELECT CAST(CASE WHEN a.QuestionTypeAtStart IS NOT NULL THEN 2 ELSE 3 END AS int),
       COALESCE(a.QuestionTypeAtStart, q.QuestionType),
       CASE WHEN a.QuestionTypeAtStart IS NOT NULL THEN a.OptionsJsonAtStart ELSE q.OptionsJson END,
       CASE WHEN a.QuestionTypeAtStart IS NOT NULL THEN a.AnswerKeyJsonAtStart ELSE q.AnswerKeyJson END
FROM dbo.ExamAttemptAnswers a
JOIN dbo.ExamAttempts t ON t.Id = a.AttemptId
LEFT JOIN dbo.Questions q ON q.Id = a.QuestionId
WHERE t.Status = @doing AND t.VoidedAtUtc IS NULL;";
                        cmd.Parameters.Add("@doing", SqlDbType.Int).Value = (int)ExamAttemptStatus.Doing;
                        using (var reader = cmd.ExecuteReader(CommandBehavior.SequentialAccess))
                        {
                            while (reader.Read())
                            {
                                int category = reader.GetInt32(0);
                                int type = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                                string options = ReadBounded(reader, 2, QuestionJson.MaxOptionsLength);
                                string key = ReadBounded(reader, 3, QuestionJson.MaxAnswerLength);
                                string bucket = (category == 1 ? Current : category == 2 ? Pinned : Legacy) +
                                    " type=" + type.ToString(CultureInfo.InvariantCulture);
                                if (!counts.TryGetValue(bucket, out var count)) counts[bucket] = count = new long[2];
                                count[0]++;
                                if (!QuestionJson.KeyMatchesOptions((QuestionType)type, options, key)) count[1]++;
                            }
                        }
                    }
                }
                long invalid = 0, total = 0;
                foreach (var bucket in counts)
                {
                    Console.WriteLine("{0} total={1} invalid={2}", bucket.Key, bucket.Value[0], bucket.Value[1]);
                    total += bucket.Value[0]; invalid += bucket.Value[1];
                }
                Console.WriteLine("Inventory total={0} invalid={1}; no writes or repairs.", total, invalid);
                return invalid == 0 ? 0 : 2;
            }
            catch (Exception)
            {
                Console.Error.WriteLine("Inventory failed closed; verify isolated LocalDB copy, expected catalog, schema and read access. No payload/connection details emitted.");
                return 1;
            }
        }

        private static string ReadBounded(SqlDataReader reader, int ordinal, int limit)
        {
            if (reader.IsDBNull(ordinal)) return null;
            long len = reader.GetChars(ordinal, 0, null, 0, 0);
            if (len > limit) return null;
            var buffer = new char[(int)len];
            if (reader.GetChars(ordinal, 0, buffer, 0, buffer.Length) != len)
                throw new InvalidOperationException();
            return new string(buffer);
        }
    }
}
