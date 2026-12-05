using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    public partial class SyncLinkedGoogleAccountEmails : DbMigration
    {
        public override void Up()
        {
            Sql(@"
WITH RankedLinks AS (
    SELECT UserId, LOWER(LTRIM(RTRIM(ProviderEmail))) AS GoogleEmail,
           ROW_NUMBER() OVER (PARTITION BY UserId ORDER BY LinkedAt DESC, Id DESC) AS LinkRank
    FROM dbo.UserLogins
    WHERE Provider = 2
), Candidates AS (
    SELECT UserId, GoogleEmail, COUNT(*) OVER (PARTITION BY GoogleEmail) AS ClaimCount
    FROM RankedLinks
    WHERE LinkRank = 1 AND GoogleEmail <> N''
)
UPDATE users
SET Email = candidate.GoogleEmail
FROM dbo.Users AS users
INNER JOIN Candidates AS candidate ON candidate.UserId = users.Id
WHERE candidate.ClaimCount = 1
    AND CONVERT(varbinary(300), users.Email) <> CONVERT(varbinary(300), candidate.GoogleEmail)
    AND NOT EXISTS (
        SELECT 1 FROM dbo.Users AS other
        WHERE other.Id <> users.Id
            AND (LOWER(other.Username) = candidate.GoogleEmail OR LOWER(other.Email) = candidate.GoogleEmail)
    );");
        }

        public override void Down()
        {
            // The original addresses cannot be reconstructed.
        }
    }
}
