using System.Data.Entity.Migrations;

namespace itexam_v2.Migrations
{
    public partial class AddLocalLoginThrottle : DbMigration
    {
        public override void Up()
        {
            // Operational table accessed only by the parameterized throttle service. Store
            // domain-separated digests, never usernames, passwords or raw network addresses.
            Sql(@"CREATE TABLE dbo.LocalLoginThrottleBuckets (
                BucketKey char(64) NOT NULL CONSTRAINT PK_LocalLoginThrottleBuckets PRIMARY KEY,
                ExpiresAtUtc datetime2(3) NOT NULL,
                AttemptCount int NOT NULL CONSTRAINT CK_LocalLoginThrottleBuckets_AttemptCount CHECK (AttemptCount >= 0)
            );
            CREATE INDEX IX_LocalLoginThrottleBuckets_Expiry
                ON dbo.LocalLoginThrottleBuckets(ExpiresAtUtc);");
        }

        public override void Down()
        {
            // Expired/in-flight operational throttle state only; no users or exam data.
            DropTable("dbo.LocalLoginThrottleBuckets");
        }
    }
}
