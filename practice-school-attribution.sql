-- Run against a read-only replica or with a read-only account before rollout.
-- The creator's and students' current schools are evidence, not ownership.
-- Confirm each unassigned topic's historical owner from records or leave it
-- unassigned. Do not assign a topic based on a single current affiliation.
SELECT t.Id AS TopicId,
       t.Title,
       t.CreatedAt,
       t.CreatedByUserId,
       creator.SchoolId AS CreatorCurrentSchoolId,
       evidence.StudentCurrentSchoolId,
       COALESCE(evidence.PracticeCount, 0) AS PracticeCount
FROM dbo.PracticeTopics AS t
LEFT JOIN dbo.Users AS creator ON creator.Id = t.CreatedByUserId
LEFT JOIN (
    SELECT p.TopicId, student.SchoolId AS StudentCurrentSchoolId, COUNT_BIG(*) AS PracticeCount
    FROM dbo.StudentPractices AS p
    LEFT JOIN dbo.Users AS student ON student.Id = p.StudentId
    GROUP BY p.TopicId, student.SchoolId
) AS evidence ON evidence.TopicId = t.Id
WHERE t.SchoolId IS NULL
ORDER BY t.Id, evidence.StudentCurrentSchoolId;

-- School staff cannot see these submissions. Missing topic/student ownership
-- or disagreement may require historical evidence (for example, transfers or
-- a formerly shared topic). Keep the original submissions and files intact.
SELECT p.Id AS PracticeId,
       p.TopicId,
       p.StudentId,
       p.CreatedAt,
       t.SchoolId AS TopicSchoolId,
       student.SchoolId AS StudentCurrentSchoolId,
       CASE
           WHEN t.Id IS NULL THEN 'Missing topic'
           WHEN t.SchoolId IS NULL THEN 'Unassigned topic'
           WHEN student.SchoolId IS NULL THEN 'Unknown student school'
           ELSE 'Topic and student schools differ'
       END AS AttributionIssue
FROM dbo.StudentPractices AS p
LEFT JOIN dbo.PracticeTopics AS t ON t.Id = p.TopicId
LEFT JOIN dbo.Users AS student ON student.Id = p.StudentId
WHERE t.SchoolId IS NULL OR student.SchoolId IS NULL OR t.SchoolId <> student.SchoolId
ORDER BY p.Id;
