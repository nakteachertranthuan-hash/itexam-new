using System.Linq;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class MigrationSeedTests
    {
        [Test]
        public void SeedsSampleDataForAnEmptyUsersTable()
        {
            Assert.That(Configuration.ShouldSeedSampleData(Enumerable.Empty<AppUser>().AsQueryable()), Is.True);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SkipsSampleDataWhenAnyUserExists(bool isActive)
        {
            var users = new[] { new AppUser { Username = "existing_user", IsActive = isActive } };

            Assert.That(Configuration.ShouldSeedSampleData(users.AsQueryable()), Is.False);
        }
    }
}
