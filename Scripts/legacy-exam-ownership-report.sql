-- Run manually on a restored backup copy only. Export the result as CSV with headers.
-- Set afterExamId to the last examId from the previous page. Keep only independently
-- verified rows and fill schoolId/evidenceNote before pasting into the review workflow.
-- Current school membership is evidence only, never authorization to assign.
-- Rollout gate (not paged): a nonzero count means stop before enabling isolation.
-- ExpiresAt uses the application's local time, including its 30-second answer grace.
SELECT COUNT_BIG(*) AS activeUnresolvedAttempts
FROM dbo.Exams AS e
JOIN dbo.ExamAttempts AS a ON a.ExamId = e.Id
WHERE e.SchoolId IS NULL
  AND a.Status = 1
  AND a.ExpiresAt >= DATEADD(second, -30, GETDATE());

WITH ExamPage AS (
    SELECT TOP (200) e.Id, e.SchoolId, e.CreatedByUserId
    FROM dbo.Exams AS e
    CROSS JOIN (SELECT 0 AS afterExamId) AS page
    WHERE e.SchoolId IS NULL AND e.Id > page.afterExamId
    ORDER BY e.Id
), AttemptSchool AS (
    SELECT a.ExamId, s.SchoolId,
           COUNT_BIG(*) AS AttemptCount,
           COUNT_BIG(CASE WHEN a.Status = 1 THEN 1 END) AS OpenAttempts
    FROM ExamPage AS p
    JOIN dbo.ExamAttempts AS a ON a.ExamId = p.Id
    JOIN dbo.Users AS s ON s.Id = a.StudentId
    GROUP BY a.ExamId, s.SchoolId
), Evidence AS (
    SELECT ExamId, SUM(AttemptCount) AS AttemptCount, SUM(OpenAttempts) AS OpenAttempts,
           COUNT(SchoolId) AS KnownSchoolCount, MIN(SchoolId) AS FirstSchoolId,
           SUM(CASE WHEN SchoolId IS NULL THEN AttemptCount ELSE 0 END) AS UnknownSchoolAttempts
    FROM AttemptSchool
    GROUP BY ExamId
)
SELECT p.Id AS examId, CAST('' AS varchar(11)) AS schoolId,
       CAST('' AS nvarchar(500)) AS evidenceNote, p.SchoolId AS currentExamSchoolId,
       c.Id AS creatorId, c.FullName AS creatorName, c.SchoolId AS creatorCurrentSchoolId,
       STUFF((
           SELECT ';' + CONVERT(varchar(11), a.SchoolId)
           FROM AttemptSchool AS a WHERE a.ExamId = p.Id AND a.SchoolId IS NOT NULL
           ORDER BY a.SchoolId FOR XML PATH(''), TYPE
       ).value('.', 'varchar(max)'), 1, 1, '') AS attemptingStudentSchoolIds,
       COALESCE(e.AttemptCount, 0) AS attemptCount,
       COALESCE(e.OpenAttempts, 0) AS openAttempts,
       COALESCE(e.UnknownSchoolAttempts, 0) AS attemptsWithoutSchool,
       CASE WHEN e.KnownSchoolCount > 1
                 OR (c.SchoolId IS NOT NULL AND e.FirstSchoolId <> c.SchoolId) THEN 'Conflict'
            WHEN e.KnownSchoolCount = 1 OR c.SchoolId IS NOT NULL THEN 'Lead only'
            ELSE 'Unresolved' END AS evidenceClassification
FROM ExamPage AS p
JOIN dbo.Users AS c ON c.Id = p.CreatedByUserId
LEFT JOIN Evidence AS e ON e.ExamId = p.Id
ORDER BY p.Id;
