using System;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using itexam_v2.Helpers.Security;
using itexam_v2.Models.Entities;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class AccountActivationTests
    {
        [Test]
        public void GeneratedCodesAreUnambiguousAndDistinct()
        {
            var codes = Enumerable.Range(0, 200).Select(_ => AccountActivation.GenerateCode()).ToList();

            Assert.That(codes.Distinct().Count(), Is.EqualTo(codes.Count));
            Assert.That(codes, Has.All.Match(@"^[A-HJKMNP-Z2-9]{5}-[A-HJKMNP-Z2-9]{5}$"));
        }

        [Test]
        public void UnactivatedAccountIsBlockedEvenWithTheDefaultPassword()
        {
            var user = ImportedUser("ABCDE-23456");

            Assert.That(AccountActivation.RequiresActivation(user), Is.True);
            Assert.That(user.ActivationCodeHash, Does.StartWith("1000."));
            Assert.That(user.PasswordHash, Does.StartWith(PasswordHasherHelper.CurrentIterations + "."));
            Assert.That(PasswordHasherHelper.VerifyPassword("123456", user.PasswordHash), Is.True);
        }

        [Test]
        public void LegacyActivationHashStillRejectsWrongCodeAndAcceptsCorrectCode()
        {
            var user = ImportedUser("ABCDE-23456");
            string legacyHash = PasswordHasherHelper.HashSecret("ABCDE23456", 10000);
            user.ActivationCodeHash = legacyHash;

            Assert.That(legacyHash, Does.StartWith("10000."));
            Assert.That(AccountActivation.TryActivate(user, "ABCDE-23457", "matkhau-rieng"), Is.False);
            Assert.That(user.ActivationCodeHash, Is.EqualTo(legacyHash));
            Assert.That(AccountActivation.TryActivate(user, " abcde-23456 ", "matkhau-rieng"), Is.True);
            Assert.That(user.ActivationCodeHash, Is.Null);
            Assert.That(user.PasswordHash, Does.StartWith(PasswordHasherHelper.CurrentIterations + "."));
        }

        [Test]
        public void CorrectCodeSetsOwnPasswordAndCanOnlyBeUsedOnce()
        {
            var user = ImportedUser("ABCDE-23456");
            string stamp = user.SecurityStamp;

            Assert.That(AccountActivation.TryActivate(user, " abcde23456 ", "matkhau-rieng"), Is.True);
            Assert.That(AccountActivation.RequiresActivation(user), Is.False);
            Assert.That(PasswordHasherHelper.VerifyPassword("matkhau-rieng", user.PasswordHash), Is.True);
            Assert.That(PasswordHasherHelper.VerifyPassword("123456", user.PasswordHash), Is.False);
            Assert.That(user.SecurityStamp, Is.Not.EqualTo(stamp));

            Assert.That(AccountActivation.TryActivate(user, "ABCDE-23456", "chiem-quyen"), Is.False);
            Assert.That(PasswordHasherHelper.VerifyPassword("matkhau-rieng", user.PasswordHash), Is.True);
        }

        [TestCase("ABCDE-23457")]
        [TestCase("")]
        [TestCase("123456")]
        public void WrongCodeChangesNothing(string code)
        {
            var user = ImportedUser("ABCDE-23456");
            string hash = user.PasswordHash;

            Assert.That(AccountActivation.TryActivate(user, code, "matkhau-rieng"), Is.False);
            Assert.That(user.PasswordHash, Is.EqualTo(hash));
            Assert.That(AccountActivation.RequiresActivation(user), Is.True);
        }

        [Test]
        public void LockedOrOrdinaryAccountsCannotBeActivated()
        {
            var locked = ImportedUser("ABCDE-23456");
            locked.IsActive = false;
            Assert.That(AccountActivation.TryActivate(locked, "ABCDE-23456", "matkhau-rieng"), Is.False);

            var ordinary = new AppUser { IsActive = true, PasswordHash = PasswordHasherHelper.HashPassword("cu") };
            Assert.That(AccountActivation.TryActivate(ordinary, "ABCDE-23456", "matkhau-rieng"), Is.False);
            Assert.That(PasswordHasherHelper.VerifyPassword("cu", ordinary.PasswordHash), Is.True);
        }

        [Test]
        public void PasswordPolicyUpgradesLegacyOnlyAfterCorrectProofAndKeepsOldReaderCompatible()
        {
            const string password = "synthetic-vietnamese-Đ-123";
            var legacy = PasswordHasherHelper.HashSecret(password, 10000);
            Assert.That(PasswordHasherHelper.VerifyForSignIn(password + "wrong", legacy, out string rejected), Is.False);
            Assert.That(rejected, Is.Null);
            Assert.That(PasswordHasherHelper.VerifyForSignIn(password, legacy, out string upgraded), Is.True);
            Assert.That(upgraded, Does.StartWith(PasswordHasherHelper.CurrentIterations + "."));
            Assert.That(upgraded, Is.Not.EqualTo(legacy));
            Assert.That(PasswordHasherHelper.VerifyForSignIn(password, upgraded, out string none), Is.True);
            Assert.That(none, Is.Null);
            // Exact wire format and KDF from the pre-upgrade reader. Rollback does
            // not require resetting passwords or restoring an older password DB.
            string[] fields = upgraded.Split('.');
            Assert.That(fields.Length, Is.EqualTo(3));
            using (var previousReader = new Rfc2898DeriveBytes(password, Convert.FromBase64String(fields[1]),
                int.Parse(fields[0]), HashAlgorithmName.SHA256))
                Assert.That(previousReader.GetBytes(32), Is.EqualTo(Convert.FromBase64String(fields[2])));
            Assert.That(PasswordHasherHelper.HashPassword(password), Is.Not.EqualTo(upgraded), "new random salt");
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("not-a-hash")]
        [TestCase("0.AAAAAAAA.AAAAAAAA")]
        [TestCase("2147483647.AAAAAAAA.AAAAAAAA")]
        [TestCase("10000.!.!")]
        public void InvalidPasswordRecordsFailClosed(string storedHash)
        {
            Assert.That(PasswordHasherHelper.VerifyPassword("synthetic-password", storedHash), Is.False);
        }

        [Test]
        public void PasswordPolicyMeasuresCurrentKdfCostOnThisRunner()
        {
            const string password = "synthetic-benchmark-password";
            var times = new long[3];
            for (int i = 0; i < times.Length; i++)
            {
                var start = Stopwatch.StartNew();
                string hash = PasswordHasherHelper.HashPassword(password);
                times[i] = start.ElapsedMilliseconds;
                Assert.That(PasswordHasherHelper.VerifyPassword(password, hash), Is.True);
            }
            Array.Sort(times);
            TestContext.Progress.WriteLine("PBKDF2-HMAC-SHA256 V2 600000 iterations, C# .NET Framework hasher ms: "
                + string.Join("/", times) + " median=" + times[1]);

            // Synthetic sequential path measurements; not an IIS/NAT capacity test.
            var legacy = PasswordHasherHelper.HashSecret(password, 10000);
            var current = PasswordHasherHelper.HashPassword(password);
            MeasurePasswordPath("legacy-verify-only", () =>
                Assert.That(PasswordHasherHelper.VerifyPassword(password, legacy), Is.True));
            MeasurePasswordPath("current-verify", () =>
                Assert.That(PasswordHasherHelper.VerifyForSignIn(password, current, out string none), Is.True));
            MeasurePasswordPath("legacy-first-signin-upgrade", () =>
            {
                Assert.That(PasswordHasherHelper.VerifyForSignIn(password, legacy, out string upgraded), Is.True);
                Assert.That(upgraded, Is.Not.Null);
            });
            MeasurePasswordPath("legacy-wrong-topup", () =>
                Assert.That(PasswordHasherHelper.VerifyForSignIn(password + "-wrong", legacy, out string none), Is.False));
            MeasurePasswordPath("unknown-account-dummy", () =>
                Assert.That(PasswordHasherHelper.VerifyForSignIn(password, null, out string none), Is.False));
        }

        private static void MeasurePasswordPath(string label, Action operation)
        {
            using (var process = Process.GetCurrentProcess())
            {
                TimeSpan cpuStart = process.TotalProcessorTime;
                var stopwatch = Stopwatch.StartNew();
                operation();
                stopwatch.Stop();
                process.Refresh();
                TestContext.Progress.WriteLine(label + ": wall-ms=" + stopwatch.ElapsedMilliseconds +
                    ", approximate-process-cpu-ms=" + (long)(process.TotalProcessorTime - cpuStart).TotalMilliseconds);
            }
        }

        private static AppUser ImportedUser(string code)
        {
            return new AppUser
            {
                Username = "hs01",
                IsActive = true,
                PasswordHash = PasswordHasherHelper.HashPassword("123456"),
                ActivationCodeHash = AccountActivation.HashCode(code)
            };
        }
    }
}
