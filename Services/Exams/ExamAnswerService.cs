using System;
using System.Data;
using System.Data.Entity;
using System.Data.SqlClient;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers;
using itexam_v2.Services.Questions;

namespace itexam_v2.Services.Exams
{
    internal enum AnswerWriteOutcome { NotFound, Saved, SchoolUnavailable, Submitted, Expired, MissingQuestion, Conflict, InvalidPayload }

    internal sealed class AnswerWriteResult
    {
        public AnswerWriteOutcome Outcome => (AnswerWriteOutcome)OutcomeCode;
        public int OutcomeCode { get; set; }
        public long? AnswerRevision { get; set; }
    }


    /// <summary>SQL answer mutation using the caller's context and the same attempt lock as submission.</summary>
    internal sealed class ExamAnswerService
    {
        private readonly ItExamDbContext _db;
        private readonly IClock _clock;

        internal ExamAnswerService(ItExamDbContext db, IClock clock)
        {
            _db = db;
            _clock = clock;
        }

        internal async Task<AnswerWriteResult> WriteAnswerAsync(
            int attemptId, int questionId, UserSessionModel student, string answerJson, bool? isFlagged, long? expectedRevision = null)
        {
            if (!student.IsStudent)
                return new AnswerWriteResult();

            QuestionType? payloadType = null;
            if (!isFlagged.HasValue && !QuestionJson.TryReadStudentAnswer(answerJson, out payloadType))
                return new AnswerWriteResult { OutcomeCode = (int)AnswerWriteOutcome.InvalidPayload };

            using (LoadMetrics.MeasureTransaction())
            using (var transaction = _db.Database.BeginTransaction())
            {
                // Acquire the same attempt lock as submission before timing or touching the answer row.
                if (!(await ExamWorkflowService.LockStudentAttemptIdAsync(_db, attemptId, student.UserId)).HasValue)
                    return new AnswerWriteResult();

                var now = _clock.LegacyLocalNow();
                var assignments = isFlagged.HasValue
                    ? "IsFlagged = @isFlagged"
                    : "StudentAnswerJson = @answerJson, AnswerRevision = AnswerRevision + 1, UpdatedAt = @now";
                var revisionPredicate = isFlagged.HasValue ? "" : " AND answer.AnswerRevision = @expectedRevision";
                // Compare bytes/length rather than a case-insensitive SQL collation. A lost ACK can be
                // retried without a second write only when the exact previous update is still current.
                // Validate supplied schema against the pinned question in this same SQL command.
                // Legacy attempts may use the current question; no separate read/TOCTOU round trip.
                var payloadPredicate = "(@payloadType IS NULL OR COALESCE(answer.QuestionTypeAtStart, payloadQuestion.QuestionType) = @payloadType)";
                var retryPredicate = isFlagged.HasValue ? "1 = 0" : payloadPredicate + @" AND answer.AnswerRevision - 1 = @expectedRevision
                    AND ((answer.StudentAnswerJson IS NULL AND @answerJson IS NULL) OR
                    (DATALENGTH(answer.StudentAnswerJson) = DATALENGTH(@answerJson) AND
                     CONVERT(varbinary(max), answer.StudentAnswerJson) = CONVERT(varbinary(max), @answerJson)))";
                var writeParameter = isFlagged.HasValue
                    ? new SqlParameter("@isFlagged", SqlDbType.Bit) { Value = isFlagged.Value }
                    : new SqlParameter("@answerJson", SqlDbType.NVarChar, -1) { Value = (object)answerJson ?? DBNull.Value };
                var result = await _db.Database.SqlQuery<AnswerWriteResult>($@"
DECLARE @written table (AnswerRevision bigint);
UPDATE answer
SET {assignments}
OUTPUT inserted.AnswerRevision INTO @written
FROM dbo.ExamAttemptAnswers AS answer
JOIN dbo.ExamAttempts AS attempt ON attempt.Id = answer.AttemptId
JOIN dbo.Exams AS exam ON exam.Id = attempt.ExamId
LEFT JOIN dbo.Questions AS payloadQuestion ON payloadQuestion.Id = answer.QuestionId AND answer.QuestionTypeAtStart IS NULL
WHERE attempt.Id = @attemptId AND attempt.StudentId = @studentId
  AND exam.SchoolId = @schoolId AND attempt.Status = @doing
  AND CONVERT(datetime2(3), attempt.ExpiresAt) >= @cutoff AND answer.QuestionId = @questionId
  AND {payloadPredicate}{revisionPredicate};

IF EXISTS (SELECT 1 FROM @written)
    SELECT {(int)AnswerWriteOutcome.Saved} AS OutcomeCode, AnswerRevision FROM @written;
ELSE
    SELECT CASE
             WHEN exam.SchoolId IS NULL THEN {(int)AnswerWriteOutcome.SchoolUnavailable}
             WHEN @schoolId IS NULL OR exam.SchoolId <> @schoolId THEN {(int)AnswerWriteOutcome.NotFound}
             WHEN attempt.Status <> @doing THEN {(int)AnswerWriteOutcome.Submitted}
             WHEN CONVERT(datetime2(3), attempt.ExpiresAt) < @cutoff THEN {(int)AnswerWriteOutcome.Expired}
             WHEN answer.Id IS NULL THEN {(int)AnswerWriteOutcome.MissingQuestion}
             WHEN @payloadType IS NOT NULL AND (COALESCE(answer.QuestionTypeAtStart, payloadQuestion.QuestionType) IS NULL
                 OR COALESCE(answer.QuestionTypeAtStart, payloadQuestion.QuestionType) <> @payloadType) THEN {(int)AnswerWriteOutcome.InvalidPayload}
             WHEN {retryPredicate} THEN {(int)AnswerWriteOutcome.Saved}
             ELSE {(int)AnswerWriteOutcome.Conflict}
           END AS OutcomeCode,
           CASE WHEN exam.SchoolId = @schoolId AND ({retryPredicate}) THEN answer.AnswerRevision ELSE NULL END AS AnswerRevision
    FROM dbo.ExamAttempts AS attempt
    JOIN dbo.Exams AS exam ON exam.Id = attempt.ExamId
    LEFT JOIN dbo.ExamAttemptAnswers AS answer ON answer.AttemptId = attempt.Id AND answer.QuestionId = @questionId
    LEFT JOIN dbo.Questions AS payloadQuestion ON payloadQuestion.Id = answer.QuestionId AND answer.QuestionTypeAtStart IS NULL
    WHERE attempt.Id = @attemptId AND attempt.StudentId = @studentId;",
                    new SqlParameter("@attemptId", attemptId),
                    new SqlParameter("@studentId", student.UserId),
                    new SqlParameter("@schoolId", SqlDbType.Int) { Value = (object)student.SchoolId ?? DBNull.Value },
                    new SqlParameter("@doing", (int)ExamAttemptStatus.Doing),
                    new SqlParameter("@cutoff", SqlDbType.DateTime2) { Value = now.AddSeconds(-ExamExpiryPolicy.NetworkGracePeriodSeconds) },
                    new SqlParameter("@questionId", questionId),
                    new SqlParameter("@now", SqlDbType.DateTime) { Value = now },
                    new SqlParameter("@expectedRevision", SqlDbType.BigInt) { Value = (object)expectedRevision ?? DBNull.Value },
                    new SqlParameter("@payloadType", SqlDbType.Int) { Value = payloadType.HasValue ? (object)(int)payloadType.Value : DBNull.Value },
                    writeParameter).SingleOrDefaultAsync();

                transaction.Commit();
                return result ?? new AnswerWriteResult();
            }
        }

    }
}
