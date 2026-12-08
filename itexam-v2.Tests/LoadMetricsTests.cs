using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Services;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class LoadMetricsTests
    {
        [TestCase(null, false)]
        [TestCase("false", false)]
        [TestCase("1", false)]
        [TestCase("true", true)]
        public void OnlyExplicitTrueEnablesMetrics(string setting, bool expected)
        {
            Assert.That(LoadMetrics.IsEnabled(setting), Is.EqualTo(expected));
        }

        [Test]
        public void NoRequestMeansNoTimingScope()
        {
            Assert.That(LoadMetrics.Current, Is.Null);
            Assert.That(LoadMetrics.MeasureTransaction(), Is.Null);
        }

        [Test]
        public void RecordsConcurrentCallsAndLongestTransaction()
        {
            var request = new RequestMetrics();
            request.SetRoute("Exam", "OpenPractice");
            request.SetRoute("Child", "Action");
            request.Auth(2.5);
            request.Transaction(12);
            request.Transaction(6);
            Parallel.For(0, 10, _ => { request.Db(2); request.Drive(429, 3); });
            request.Drive(403, 1);
            request.Drive(0, 2);
            var log = JObject.Parse(request.ToJson(503));
            Assert.That((string)log["route"], Is.EqualTo("Exam/OpenPractice"));
            Assert.That((int)log["status"], Is.EqualTo(503));
            Assert.That((double)log["authMs"], Is.EqualTo(2.5));
            Assert.That((double)log["totalMs"], Is.GreaterThanOrEqualTo(0));
            Assert.That((int)log["dbCount"], Is.EqualTo(10));
            Assert.That((double)log["dbMs"], Is.EqualTo(20));
            Assert.That((double)log["transactionMaxMs"], Is.EqualTo(12));
            Assert.That((int)log["driveCount"], Is.EqualTo(12));
            Assert.That((double)log["driveMs"], Is.EqualTo(33));
            Assert.That((int)log["driveStatuses"]["429"], Is.EqualTo(10));
            Assert.That((int)log["driveStatuses"]["403"], Is.EqualTo(1));
            Assert.That((int)log["driveStatuses"]["transport"], Is.EqualTo(1));
        }

        [Test]
        public void LogsOnlyTheMetricSchemaAndAllowlistedReasons()
        {
            var request = new RequestMetrics();
            request.DriveErrorReason("userRateLimitExceeded");
            request.DriveErrorReason("https://drive.google.com/file/private-id?token=secret student@example.test");
            var json = request.ToJson(200);
            var log = JObject.Parse(json);
            CollectionAssert.AreEquivalent(new[] { "utc", "route", "status", "totalMs", "authMs",
                "dbCount", "dbMs", "transactionMaxMs", "driveCount", "driveMs", "driveStatuses",
                "driveErrorReasons" }, log.Properties().Select(property => property.Name));
            Assert.That((int)log["driveErrorReasons"]["userRateLimitExceeded"], Is.EqualTo(1));
            Assert.That((int)log["driveErrorReasons"]["other"], Is.EqualTo(1));
            Assert.That(json, Does.Not.Contain("private-id").And.Not.Contain("secret").And.Not.Contain("@"));
        }
    }
}
