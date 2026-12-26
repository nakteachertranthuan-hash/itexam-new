using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Diagnostics;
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
                var counts = new SortedDictionary<string, long[]>(StringComparer.Ordinal);
                long rowsScanned = 0, charsScanned = 0;
                var timer = Stopwatch.StartNew();
                using (var conn = OpenGuardedConnection())
                {
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 90;
                        cmd.CommandText = @"SELECT CAST(1 AS int), QuestionType, OptionsJson, AnswerKeyJson, CAST(1 AS bit), CAST(1 AS bit), CAST(NULL AS nvarchar(max))
FROM dbo.Questions WHERE IsActive = 1
UNION ALL
SELECT CAST(CASE WHEN a.QuestionTypeAtStart IS NOT NULL THEN 2 ELSE 3 END AS int),
       COALESCE(a.QuestionTypeAtStart, q.QuestionType),
       CASE WHEN a.QuestionTypeAtStart IS NOT NULL THEN a.OptionsJsonAtStart ELSE q.OptionsJson END,
       CASE WHEN a.QuestionTypeAtStart IS NOT NULL THEN a.AnswerKeyJsonAtStart ELSE q.AnswerKeyJson END,
       CAST(CASE WHEN a.QuestionTypeAtStart IS NOT NULL OR (q.Id IS NOT NULL AND eq.QuestionId IS NOT NULL)
            OR q.QuestionType = @practice THEN 1 ELSE 0 END AS bit),
       CAST(CASE WHEN a.QuestionTypeAtStart IS NOT NULL AND a.QuestionTypeAtStart <> @practice
            AND a.MaxScoreAtStart IS NULL AND eq.QuestionId IS NULL THEN 0 ELSE 1 END AS bit),
       a.StudentAnswerJson
FROM dbo.ExamAttemptAnswers a
JOIN dbo.ExamAttempts t ON t.Id = a.AttemptId
LEFT JOIN dbo.Questions q ON q.Id = a.QuestionId
LEFT JOIN dbo.ExamQuestions eq ON eq.ExamId = t.ExamId AND eq.QuestionId = a.QuestionId
WHERE t.Status = @doing AND t.VoidedAtUtc IS NULL;";
                        cmd.Parameters.Add("@doing", SqlDbType.Int).Value = (int)ExamAttemptStatus.Doing;
                        cmd.Parameters.Add("@practice", SqlDbType.Int).Value = (int)QuestionType.CloudPractice;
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
                                bool hasGradeSource = reader.GetBoolean(4);
                                bool maxKnown = reader.GetBoolean(5);
                                string rawAnswer = ReadBounded(reader, 6, QuestionJson.MaxAnswerLength, out bool answerOversized);
                                rowsScanned++;
                                charsScanned += (options?.Length ?? 0) + (key?.Length ?? 0) + (rawAnswer?.Length ?? 0);
                                if (rowsScanned > 250000 || charsScanned > 512L * 1024 * 1024 || timer.Elapsed > TimeSpan.FromMinutes(5))
                                    throw new InvalidOperationException();
                                if (!counts.TryGetValue(bucket, out var count)) counts[bucket] = count = new long[7];
                                count[0]++;
                                bool invalid = false;
                                if (!hasGradeSource) { invalid = true; count[2]++; }
                                else if (!maxKnown) { invalid = true; count[3]++; }
                                else if (!QuestionJson.KeyMatchesOptions((QuestionType)type, options, key)) { invalid = true; count[4]++; }
                                if (category != 1 && (QuestionType)type != QuestionType.CloudPractice)
                                {
                                    var status = answerOversized ? QuestionJson.StoredAnswerKind.Ambiguous :
                                        QuestionJson.ReadStoredAnswer(rawAnswer, (QuestionType)type, out _);
                                    if (status == QuestionJson.StoredAnswerKind.Ambiguous) { invalid = true; count[5]++; }
                                    else if (status == QuestionJson.StoredAnswerKind.CompatibleLegacy) count[6]++;
                                }
                                if (invalid) count[1]++;
                            }
                        }
                    }
                }
                long totalInvalid = 0, total = 0;
                foreach (var bucket in counts)
                {
                    Console.WriteLine("{0} total={1} invalid={2} missing_question_link={3} unknown_maximum={4} invalid_key_schema={5} ambiguous_ack={6} compatible_legacy_ack={7}",
                        bucket.Key, bucket.Value[0], bucket.Value[1], bucket.Value[2], bucket.Value[3], bucket.Value[4], bucket.Value[5], bucket.Value[6]);
                    total += bucket.Value[0]; totalInvalid += bucket.Value[1];
                }
                Console.WriteLine("Inventory total={0} invalid={1}; no writes or repairs.", total, totalInvalid);
                return totalInvalid == 0 ? 0 : 2;
            }
            catch (Exception)
            {
                Console.Error.WriteLine("Inventory failed closed; verify isolated LocalDB copy, expected catalog, schema and read access. No payload/connection details emitted.");
                return 1;
            }
        }

        internal static SqlConnection OpenGuardedConnection()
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
                !string.IsNullOrEmpty(sql.UserID) || !string.IsNullOrEmpty(sql.Password) || sql.UserInstance)
                throw new InvalidOperationException();
            var conn = new SqlConnection(sql.ConnectionString);
            try
            {
                conn.Open();
                using (var guard = conn.CreateCommand())
                {
                    guard.CommandText = "SELECT DB_NAME()";
                    if (!string.Equals((string)guard.ExecuteScalar(), expected, StringComparison.Ordinal))
                        throw new InvalidOperationException();
                }
                return conn;
            }
            catch { conn.Dispose(); throw; }
        }

        private static string ReadBounded(SqlDataReader reader, int ordinal, int limit) =>
            ReadBounded(reader, ordinal, limit, out _);

        internal static string ReadBounded(SqlDataReader reader, int ordinal, int limit, out bool oversized)
        {
            oversized = false;
            if (reader.IsDBNull(ordinal)) return null;
            long len = reader.GetChars(ordinal, 0, null, 0, 0);
            if (len > limit) { oversized = true; return null; }
            var buffer = new char[(int)len];
            if (reader.GetChars(ordinal, 0, buffer, 0, buffer.Length) != len)
                throw new InvalidOperationException();
            return new string(buffer);
        }
    }
}
